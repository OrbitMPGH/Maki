import { useLingui } from '@lingui/react/macro'
import { formatNumber, formatPercent } from '../../../format'

export function StopHistogram({ buckets, medianFraction }:  { buckets: number[]; medianFraction: number | null }) {
  const { t } = useLingui()
  const max = Math.max(1, ...buckets)
  const medianIndex = medianFraction === null ? null : Math.min(buckets.length - 1, Math.floor(medianFraction * buckets.length))
  return (
    <div className="stats-hist">
      {buckets.map((count, i) => {
        const isMedian = i === medianIndex
        return (
          <div className="stats-hist-col" key={i}>
            <span className="stats-hist-value">{formatNumber(count)}</span>
            <div className="stats-hist-bar" style={{ height: `${(count / max) * 100}%`, background: isMedian ? 'var(--neutral)' : undefined }} />
            <span className="stats-hist-label">{formatPercent(i / buckets.length)}</span>
            {medianIndex !== null && <span className="stats-hist-note">{isMedian && t`Median`}</span>}
          </div>
        )
      })}
    </div>
  )
}
