import type { ReactNode } from 'react'
import { Group, SegmentedControl } from '@mantine/core'
import { useLingui } from '@lingui/react/macro'
import type { ActivityTotals } from '../../../api/hooks'
import { EmptyState } from '../../../components/ui/EmptyState'
import { Panel } from '../../../components/ui/Panel'
import { PanelTitle } from '../../../components/ui/PanelTitle'
import { IconCalendarStats } from '../../../lib/icons'
import ReadingTimelineChart from '../ReadingTimelineChart'
import { timelineIsEmpty, type TimelineBar, type TimelineMetric } from './timeline'

/** The bars over the window, with the switch between chapters and time. */
export function TimelinePanel({
  bars,
  metric,
  onMetric,
  totals,
  windowLabel,
  onPress,
  tip,
}: {
  bars: TimelineBar[]
  metric: TimelineMetric
  onMetric: (metric: TimelineMetric) => void
  totals: ActivityTotals
  windowLabel: string
  onPress?: (bucket: string) => void
  tip?: (bucket: string) => ReactNode
}) {
  const { t } = useLingui()
  // A month bucket is "2026-12", a day bucket "2026-12-25".
  const timelineTitle = bars[0]?.key.length === 7 ? t`Month by month` : t`Day by day`
  return (
    <Panel p="md">
      <Group justify="space-between" align="flex-start" className="panel-title-row">
        <PanelTitle icon={IconCalendarStats}>{timelineTitle}</PanelTitle>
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
          onPress={onPress}
          tip={tip}
        />
      )}
    </Panel>
  )
}
