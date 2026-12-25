import { VisuallyHidden } from '@mantine/core'
import { formatNumber } from '../../../format'

export interface StandGroup {
  key: 'finished' | 'reading' | 'quiet'
  label: string
  value: number
}

/** The reader's series in one bar, a segment per group with its count inside. Empty groups are left out. */
export function StandBar({ groups }: { groups: StandGroup[] }) {
  const shown = groups.filter((g) => g.value > 0)
  return (
    <div>
      <div className="stats-stand" aria-hidden>
        {shown.map((g) => (
          <span key={g.key} className="stats-stand-seg tnum" data-kind={g.key} style={{ flexGrow: g.value }}>
            {formatNumber(g.value)}
          </span>
        ))}
      </div>
      <ul className="stats-legend">
        {shown.map((g) => (
          <li key={g.key}>
            <span className="stats-legend-swatch stats-stand-swatch" data-kind={g.key} aria-hidden />
            <VisuallyHidden>{formatNumber(g.value)} </VisuallyHidden>
            {g.label}
          </li>
        ))}
      </ul>
    </div>
  )
}
