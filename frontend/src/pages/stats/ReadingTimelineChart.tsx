import { BarChart } from '@mantine/charts'
import { statsChartProps, statsGridProps, statsSeriesColor, statsXAxisProps } from './chartTheme'

export default function ReadingTimelineChart({
  data,
  bucketCount,
  metric,
  unit,
  label,
}: {
  data: Array<Record<string, string | number>>
  bucketCount: number
  metric: 'chapters' | 'time'
  unit?: string
  label: string
}) {
  return (
    <BarChart
      h={240}
      data={data}
      dataKey="bucket"
      {...statsChartProps}
      gridProps={statsGridProps}
      xAxisProps={statsXAxisProps(bucketCount)}
      unit={unit}
      series={
        metric === 'chapters'
          ? [{ name: 'Chapters', label, color: statsSeriesColor.you }]
          : [{ name: 'Hours', label, color: statsSeriesColor.you }]
      }
    />
  )
}
