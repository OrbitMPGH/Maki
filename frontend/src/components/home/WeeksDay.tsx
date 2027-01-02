import { useEffect, useRef } from 'react'
import { Button, Skeleton } from '@mantine/core'
import { Link } from 'react-router-dom'
import { useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import { useReadingDay } from '../../api/stats'
import { formatLongBucket, formatTimeSpent } from '../../format'
import { dayFigures } from '../../pages/stats/diary/days'
import { showOwnStats } from '../../lib/pageState'
import { dayHref } from '../../pages/stats/diary/openDay'
import { ListError, listState } from '../ui/ListState'
import { SeriesLine } from '../ui/SeriesLine'
import type { WeekCell } from './ReadingWeeks'

const COVERS = 5

/** One day of Home's five weeks: what was read, and the way to it in Stats. */
export default function WeeksDay({ cell, onLeave }: { cell: WeekCell; onLeave: () => void }) {
  const { t } = useLingui()
  const { date } = cell
  const nothing = cell.chapters === 0 && cell.seconds === 0
  const query = useReadingDay(nothing ? undefined : date)
  const day = query.data?.date === date ? query.data : undefined
  const phase = listState(query)
  const heading = useRef<HTMLHeadingElement>(null)
  useEffect(() => heading.current?.focus({ preventScroll: true }), [date])

  const more = (day?.series.length ?? 0) - COVERS
  return (
    <>
      <h3 ref={heading} tabIndex={-1} className="weeks-day-title">
        {formatLongBucket(date)}
      </h3>
      <p className="weeks-day-figures">{nothing ? t`Nothing read` : dayFigures(day ? { ...day, pages: 0 } : cell)}</p>
      {!nothing && (
        <>
          {day ? (
            <div key={date} className="weeks-day-series mv-fade">
              {day.series.slice(0, COVERS).map((s, i) => (
                <SeriesLine
                  key={s.seriesId ?? `${s.title}${i}`}
                  seriesId={s.seriesId}
                  title={s.title}
                  coverUrl={s.coverUrl}
                  meta={[s.chapters > 0 && plural(s.chapters, { one: '# chapter', other: '# chapters' })]}
                  end={s.seconds > 0 && <span className="weeks-day-time tnum">{formatTimeSpent(s.seconds)}</span>}
                  onFollow={(elsewhere) => !elsewhere && onLeave()}
                />
              ))}
              {more > 0 && (
                <span className="weeks-day-more">{plural(more, { one: 'and # more series', other: 'and # more series' })}</span>
              )}
            </div>
          ) : phase === 'error' || phase === 'offline' ? (
            <ListError title={t`Couldn't load this day`} error={query.error} onRetry={query.refetch} />
          ) : (
            <div className="weeks-day-series" aria-hidden>
              {[0, 1, 2].map((i) => (
                <Skeleton key={i} h={48} />
              ))}
            </div>
          )}
          <Button component={Link} to={dayHref(date)} variant="default" size="xs"
            onClick={() => {
              showOwnStats()
              onLeave()
            }}
          >
            {t`Open this day`}
          </Button>
        </>
      )}
    </>
  )
}
