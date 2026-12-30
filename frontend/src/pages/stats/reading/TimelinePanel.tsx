import { useState } from 'react'
import { Group, SegmentedControl } from '@mantine/core'
import { useLingui } from '@lingui/react/macro'
import { useProgressSummary, type ActivityTotals } from '../../../api/hooks'
import { useReadingDays } from '../../../api/stats'
import { EmptyState } from '../../../components/ui/EmptyState'
import { Panel } from '../../../components/ui/Panel'
import { PanelTitle } from '../../../components/ui/PanelTitle'
import { IconCalendarStats } from '../../../lib/icons'
import { jumpToDiary, useOpenDay } from '../diary/openDay'
import ReadingTimelineChart from '../ReadingTimelineChart'
import type { DateRange } from '../StatsRange'
import { BarTip } from './BarTip'
import { timelineIsEmpty, type TimelineBar, type TimelineMetric } from './timeline'

// list-state-file: the bars come from the section, which shows its failure. Covers and the way to the diary only add to them.

/**
 * The bars over the window, with the switch between chapters and time. A day opens in the diary, a month
 * becomes the window. What was read in each comes with one call, the first time a bar is pointed at.
 */
export function TimelinePanel({
  bars,
  metric,
  onMetric,
  totals,
  windowLabel,
  range,
  userId,
  onMonth,
}: {
  bars: TimelineBar[]
  metric: TimelineMetric
  onMetric: (metric: TimelineMetric) => void
  totals: ActivityTotals
  windowLabel: string
  range: DateRange
  userId?: number
  onMonth?: (year: number, month: number) => void
}) {
  const { t } = useLingui()
  const [asked, setAsked] = useState(false)
  const { data, isPlaceholderData } = useReadingDays(range.from, range.to, userId, asked)
  const days = isPlaceholderData ? undefined : data
  const [, openDay] = useOpenDay()
  const { data: summary } = useProgressSummary(userId)
  // A month bucket is "2026-12", a day bucket "2026-12-25".
  const months = bars[0]?.key.length === 7
  const timelineTitle = months ? t`Month by month` : t`Day by day`
  const press = (key: string) => {
    if (months) {
      const [year, month] = key.split('-').map(Number)
      onMonth?.(year, month)
      return
    }
    openDay(key)
    jumpToDiary({ smooth: true, focus: true })
  }
  const bothFilled = !timelineIsEmpty(bars, 'chapters') && !timelineIsEmpty(bars, 'time')
  const opens = months ? onMonth !== undefined : summary?.enabled === true
  return (
    <Panel p="md">
      <Group justify="space-between" align="flex-start" className="panel-title-row">
        <PanelTitle icon={IconCalendarStats}>{timelineTitle}</PanelTitle>
        {bothFilled && (
          <SegmentedControl
            aria-label={timelineTitle}
            size="xs"
            value={metric}
            onChange={(v) => onMetric(v as TimelineMetric)}
            data={[
              { value: 'chapters', label: t`Chapters` },
              { value: 'time', label: t`Time` },
            ]}
          />
        )}
      </Group>
      {timelineIsEmpty(bars, metric) ? (
        <EmptyState
          compact
          mood="asleep"
          title={
            totals.chaptersRead === 0 && totals.readingSeconds === 0
              ? t`No activity in ${windowLabel}.`
              : metric === 'time'
                ? t`No reading time recorded.`
                : t`No chapters finished in this period.`
          }
        />
      ) : (
        <ReadingTimelineChart
          data={bars}
          bucketCount={bars.length}
          metric={metric}
          unit={metric === 'time' ? t`h` : undefined}
          label={metric === 'chapters' ? t`Chapters` : t`Hours`}
          onPress={opens ? press : undefined}
          pressLabel={months ? t`Open this month` : t`Open this day`}
          onReach={() => setAsked(true)}
          tip={(key) => {
            const bar = bars.find((b) => b.key === key)
            return bar && <BarTip bar={bar} metric={metric} days={days} />
          }}
        />
      )}
    </Panel>
  )
}
