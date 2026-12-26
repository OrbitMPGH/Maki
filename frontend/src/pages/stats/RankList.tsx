import type { Icon } from '../../lib/icons'
import { EmptyState } from '../../components/ui/EmptyState'
import { Panel } from '../../components/ui/Panel'
import { PanelTitle } from '../../components/ui/PanelTitle'
import { SeriesLine } from '../../components/ui/SeriesLine'

export interface RankItem {
  seriesId: number | null
  title: string
  coverUrl: string | null
  /** Pre-formatted, because the three lists measure different things (chapters, hours). */
  value: string
}

/**
 * A ranked series list: cover, position, title, value.
 *
 * One component for all three rankings (most read, time spent, barely touched): they only ever
 * differed in how the right-hand cell was formatted, and keeping two near-identical tables around
 * is how they drift apart.
 */
export function RankList({
  icon: RankIcon,
  title,
  items,
  emptyText,
}: {
  icon: Icon
  title: string
  items: RankItem[]
  emptyText: string
}) {
  if (items.length === 0) {
    return (
      <Panel p="md">
        <PanelTitle icon={RankIcon}>{title}</PanelTitle>
        <EmptyState compact mood="asleep" title={emptyText} />
      </Panel>
    )
  }
  return (
    <Panel p="md">
      <PanelTitle icon={RankIcon}>{title}</PanelTitle>
      <ul className="stats-rows">
        {items.map((item, i) => (
          <li className="stats-row stats-row-ranked" key={`${item.seriesId ?? item.title}-${i}`}>
            <SeriesLine
              size="sm"
              lead={<span className="tnum stats-row-rank">{i + 1}</span>}
              seriesId={item.seriesId}
              title={item.title}
              coverUrl={item.coverUrl}
              end={<span className="stats-row-value">{item.value}</span>}
            />
          </li>
        ))}
      </ul>
    </Panel>
  )
}
