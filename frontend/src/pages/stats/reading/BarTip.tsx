import { useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import type { ReadingDayDto } from '../../../api/stats'
import { formatLongBucket, formatNumber, formatTimeSpent } from '../../../format'
import { bucketSeries } from '../diary/days'
import { StatsCover } from '../StatsCover'
import type { TimelineBar, TimelineMetric } from './timeline'

const COVERS = 3

/** What one bar stands for: its day or month, its figure and the series that lead it. `days` come later. */
export function BarTip({ bar, metric, days }: { bar: TimelineBar; metric: TimelineMetric; days: ReadingDayDto[] | undefined }) {
  const { t } = useLingui()
  const chapters = bar.Chapters
  // A day can have time on it and no finished chapter, and the other way round.
  const by = (metric === 'time' ? bar.seconds > 0 || chapters === 0 : chapters === 0) ? 'seconds' : 'chapters'
  const say = (value: number) =>
    by === 'seconds' ? formatTimeSpent(value) : plural(value, { one: '# chapter', other: '# chapters' })
  const value = by === 'seconds' ? bar.seconds : chapters
  const series = days && bucketSeries(days, bar.key, by, COVERS)
  const rest = series && series.rest > 0 ? (by === 'seconds' ? formatTimeSpent(series.rest) : formatNumber(series.rest)) : undefined
  const restSeries = series?.restSeries ?? 0
  return (
    <>
      <div className="bar-tip-title">{formatLongBucket(bar.key)}</div>
      <div className="bar-tip-figure">{value > 0 ? say(value) : t`Nothing read`}</div>
      {series && series.shown.length > 0 && (
        <div className="bar-tip-covers mv-fade">
          {series.shown.map((s, i) => {
            const count = s.chapters
            return (
              <StatsCover
                key={s.seriesId ?? `${s.title}${i}`}
                seriesId={s.seriesId}
                title={s.title}
                coverUrl={s.coverUrl}
                big={series.exact ? (by === 'seconds' ? formatTimeSpent(s.seconds) : t`${count} ch.`) : undefined}
                sizes="96px"
              />
            )
          })}
        </div>
      )}
      {rest && (
        <div className="bar-tip-rest">
          {restSeries > 0
            ? plural(restSeries, { one: `and ${rest} more in # series`, other: `and ${rest} more in # series` })
            : t`and ${rest} more`}
        </div>
      )}
    </>
  )
}
