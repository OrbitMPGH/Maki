import '../../../styles/stats.css'
import { Fragment } from 'react'
import { Link } from 'react-router-dom'
import { VisuallyHidden } from '@mantine/core'
import { useLingui } from '@lingui/react/macro'
import type { RatedSeriesDto } from '../../../api/stats'
import { formatFixedDecimal, formatSignedDecimal } from '../../../format'

const SCALE_MAX = 10

/** Your rating against the community's, on a shared 0-10 track, one row per series. */
export function RatingDumbbell({ series }: { series: RatedSeriesDto[] }) {
  const { t } = useLingui()
  if (series.length === 0) return null

  return (
    <div className="stats-dumbbell">
      {series.map((s) => {
        const yoursPct = (Math.min(SCALE_MAX, Math.max(0, s.yours)) / SCALE_MAX) * 100
        const communityPct = (Math.min(SCALE_MAX, Math.max(0, s.community)) / SCALE_MAX) * 100
        const left = Math.min(yoursPct, communityPct)
        const width = Math.abs(yoursPct - communityPct)
        const gap = Math.round((s.yours - s.community) * 10) / 10
        const tone = gap > 0 ? 'pos' : gap < 0 ? 'neg' : undefined
        const gapLabel = formatSignedDecimal(gap)
        const yours = formatFixedDecimal(s.yours, 1)
        const crowd = formatFixedDecimal(s.community, 1)
        return (
          <Fragment key={s.seriesId}>
            <Link to={`/series/${s.seriesId}`} className="stats-dumbbell-title stats-series-link" data-tip={s.title}>
              {s.title}
            </Link>
            <VisuallyHidden>
              {t`You ${yours}, the crowd ${crowd}`}
            </VisuallyHidden>
            <span className="stats-dumbbell-track" aria-hidden>
              <span
                className="stats-dumbbell-line"
                style={{ left: `${left}%`, width: `${width}%` }}
              />
              <span
                className="stats-dumbbell-dot"
                style={{ left: `${communityPct}%` }}
                aria-hidden
              />
              <span
                className="stats-dumbbell-dot is-you"
                style={{ left: `${yoursPct}%` }}
                aria-hidden
              />
            </span>
            <span className={`stats-dumbbell-gap ${tone ?? ''}`} aria-hidden>
              {gapLabel}
            </span>
          </Fragment>
        )
      })}
    </div>
  )
}
