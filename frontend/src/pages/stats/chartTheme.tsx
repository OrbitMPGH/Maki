import type { CSSProperties } from 'react'

type ChartVars = CSSProperties & Record<`--${string}`, string>

const chartVars: ChartVars = {
  '--chart-grid-color': 'var(--border)',
  '--chart-text-color': 'var(--ink-3)',
  '--chart-cursor-fill': 'color-mix(in srgb, var(--ink) 6%, transparent)',
  '--chart-cursor-color': 'var(--border-strong)',
}

export const statsChartProps = {
  className: 'stats-chart',
  style: chartVars,
  tickLine: 'none',
  gridAxis: 'y',
  yAxisProps: { width: 64 },
} as const

export const statsSeriesColor = {
  you: 'var(--brand)',
  comparison: 'var(--neutral)',
  happening: 'var(--info)',
  done: 'var(--ok)',
  waiting: 'var(--warn)',
  failed: 'var(--danger)',
} as const

export const statsXAxisProps = (count: number) => ({ scale: 'band' as const, interval: Math.max(0, Math.ceil(count / 8) - 1) })
export const statsGridProps = { syncWithTicks: true }
