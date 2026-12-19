import { useEffect, type ComponentProps, type ReactNode, type RefObject } from 'react'
import { Group } from '@mantine/core'
import type { Icon } from '../../lib/icons'
import { EmptyState, type EmptyMood } from '../../components/ui/EmptyState'
import { listState, type ListQuery } from '../../components/ui/ListState'
import { Panel } from '../../components/ui/Panel'
import { PanelTitle } from '../../components/ui/PanelTitle'
import { ChartSkeleton } from './ChartSkeleton'
import { StatsFailed } from './StatsFailed'

export function isFailedQuery(query: { data: unknown; isError: boolean }): boolean {
  const phase = listState(query)
  return phase === 'error' || phase === 'offline'
}

export interface LegendItem {
  key?: string
  color: string
  label: ReactNode
  value?: string
}

export function StatsLegend({ items }: { items: LegendItem[] }) {
  return (
    <ul className="stats-legend">
      {items.map((item, i) => (
        <li key={item.key ?? i}>
          <span className="stats-legend-swatch" style={{ background: item.color }} aria-hidden />
          {item.value && <><b className="tnum">{item.value}</b> </>}
          {item.label}
        </li>
      ))}
    </ul>
  )
}

export function StatsPanel({
  icon,
  title,
  subtitle,
  headerEnd,
  headerMb = 'sm',
  loading,
  skeletonH = 140,
  failed,
  failedTitle,
  empty,
  emptyMood = 'asleep',
  emptyText,
  children,
  ...panelProps
}: Omit<ComponentProps<typeof Panel>, 'title'> & {
  icon?: Icon
  title: ReactNode
  subtitle?: ReactNode
  headerEnd?: ReactNode
  headerMb?: ComponentProps<typeof Group>['mb']
  loading?: boolean
  skeletonH?: number
  failed?: ListQuery | null
  failedTitle?: string
  empty?: boolean
  emptyMood?: EmptyMood
  emptyText?: string
}) {
  return (
    <Panel p="md" {...panelProps}>
      {headerEnd ? (
        <Group justify="space-between" align="flex-start" mb={headerMb}>
          <PanelTitle icon={icon}>{title}</PanelTitle>
          {headerEnd}
        </Group>
      ) : (
        <PanelTitle icon={icon}>{title}</PanelTitle>
      )}
      {subtitle && <p className="stats-panel-sub">{subtitle}</p>}
      {failed && failedTitle ? (
        <StatsFailed inCard title={failedTitle} query={failed} />
      ) : loading ? (
        <ChartSkeleton h={skeletonH} />
      ) : empty && emptyText ? (
        <EmptyState compact mood={emptyMood} title={emptyText} />
      ) : (
        children
      )}
    </Panel>
  )
}

export function useResizeObserve(ref: RefObject<HTMLElement | null>, onResize: () => void) {
  useEffect(() => {
    const el = ref.current
    if (!el || typeof ResizeObserver === 'undefined') return
    onResize()
    const ro = new ResizeObserver(onResize)
    ro.observe(el)
    return () => ro.disconnect()
  }, [ref, onResize])
}
