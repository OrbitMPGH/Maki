import type { Icon } from '../../lib/icons'
import { SeriesLink, SeriesThumb } from './SeriesLink'
import { StatsPanel } from './panelPrimitives'

export interface RankItem {
  seriesId: number | null
  title: string
  coverUrl: string | null
  value: string
}

export function RankList({ icon, title, items, emptyText }: { icon: Icon; title: string; items: RankItem[]; emptyText: string }) {
  return (
    <StatsPanel icon={icon} title={title} empty={items.length === 0} emptyText={emptyText}>
      <ul className="stats-rows" style={{ marginTop: 8 }}>
        {items.map((item, i) => (
          <li className="stats-row stats-row-ranked" key={`${item.seriesId ?? item.title}-${i}`}>
            <span className="tnum stats-row-rank">{i + 1}</span>
            <SeriesThumb url={item.coverUrl} alt={item.title} seriesId={item.seriesId} />
            <span className="stats-row-title">
              <SeriesLink id={item.seriesId} title={item.title} />
            </span>
            <span className="stats-row-value">{item.value}</span>
          </li>
        ))}
      </ul>
    </StatsPanel>
  )
}
