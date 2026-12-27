import '../../../styles/stats.css'
import { useRef, useState, type KeyboardEvent } from 'react'
import { Trans, useLingui } from '@lingui/react/macro'
import { useMediaQuery } from '@mantine/hooks'
import { formatHour, formatList, weekdayName } from '../../../format'
import { EMPTY_RING } from '../../../lib/readingMetrics'

const HOURS = Array.from({ length: 24 }, (_, h) => h)
const WEEKDAYS = Array.from({ length: 7 }, (_, d) => d)

/**
 * Weekday-by-hour heat grid. `secondsByWeekdayHour` is 168 buckets, Monday first, index
 * `weekday * 24 + hour`. Intensity is a `color-mix` of `--brand` into `--surface-2` rather than a
 * fixed palette, so it tracks the theme's own brand colour instead of a hardcoded scale.
 */
export function HourMatrix({ secondsByWeekdayHour }: { secondsByWeekdayHour: number[] }) {
  const { t } = useLingui()
  const max = Math.max(1, ...secondsByWeekdayHour)
  const gridRef = useRef<HTMLDivElement>(null)
  const [focusedIndex, setFocusedIndex] = useState(0)
  // All 24 hours fit a phone's width as slivers too thin to press one by one, so there a press on a
  // day's row says its hours.
  const slim = useMediaQuery('(max-width: 36em)', false, { getInitialValueInEffect: false })

  const dayTip = (day: number): string => {
    const cellDate = weekdayName(day, 'long')
    const hours = HOURS.flatMap((hour) => {
      const minutes = Math.round((secondsByWeekdayHour[day * 24 + hour] ?? 0) / 60)
      const hourLabel = formatHour(hour)
      return minutes > 0 ? [t`${hourLabel} ${minutes} min`] : []
    })
    if (hours.length === 0) return t`${cellDate}: nothing read`
    const list = formatList(hours)
    return t`${cellDate}: ${list}`
  }

  const onCellKeyDown = (day: number, hour: number, e: KeyboardEvent<HTMLSpanElement>) => {
    let nextDay = day
    let nextHour = hour
    if (e.key === 'ArrowRight') nextHour = Math.min(23, hour + 1)
    else if (e.key === 'ArrowLeft') nextHour = Math.max(0, hour - 1)
    else if (e.key === 'ArrowDown') nextDay = Math.min(6, day + 1)
    else if (e.key === 'ArrowUp') nextDay = Math.max(0, day - 1)
    else if (e.key === 'Home') nextHour = 0
    else if (e.key === 'End') nextHour = 23
    else return
    e.preventDefault()
    const nextIdx = nextDay * 24 + nextHour
    setFocusedIndex(nextIdx)
    gridRef.current?.querySelector<HTMLElement>(`[data-cell-index="${nextIdx}"]`)?.focus()
  }

  return (
    <div className="stats-matrix-scroll">
      <div ref={gridRef} className="stats-matrix" role="grid" aria-label={t`Reading time by weekday and hour`}>
        <div role="row" className="stats-matrix-row">
          {/* The corner over the weekday names: an empty header, so each hour lines up with its column. */}
          <span role="columnheader" className="stats-matrix-label" />
          {HOURS.map((hour) => (
            <span key={hour} role="columnheader" aria-label={formatHour(hour)} className="stats-matrix-hour">
              {hour % 6 === 0 ? formatHour(hour) : ''}
            </span>
          ))}
        </div>
        {WEEKDAYS.map((day) => (
          <div key={day} role="row" className="stats-matrix-row" data-tip={slim ? dayTip(day) : undefined}>
            <span role="rowheader" className="stats-matrix-label">
              {weekdayName(day, 'short')}
            </span>
            {HOURS.map((hour) => {
              const cellIndex = day * 24 + hour
              const seconds = secondsByWeekdayHour[cellIndex] ?? 0
              const minutes = Math.round(seconds / 60)
              const weekday = weekdayName(day, 'long')
              const hourLabel = formatHour(hour)
              const share = seconds > 0 ? 20 + (80 * seconds) / max : 0
              const tip = t`${weekday} ${hourLabel}: ${minutes} min`
              return (
                <span
                  key={hour}
                  role="gridcell"
                  className="stats-matrix-cell"
                  data-cell-index={cellIndex}
                  tabIndex={cellIndex === focusedIndex ? 0 : -1}
                  aria-label={tip}
                  data-tip={slim ? undefined : tip}
                  onFocus={() => setFocusedIndex(cellIndex)}
                  onKeyDown={(e) => onCellKeyDown(day, hour, e)}
                  style={
                    seconds > 0
                      ? { background: `color-mix(in srgb, var(--brand) ${share}%, var(--surface-2))` }
                      : undefined
                  }
                />
              )
            })}
          </div>
        ))}
      </div>
      <div className="stats-matrix-scale">
        <Trans>Less</Trans>
        <span style={{ background: 'var(--surface-2)', boxShadow: EMPTY_RING }} />
        <span style={{ background: 'color-mix(in srgb, var(--brand) 60%, var(--surface-2))' }} />
        <span style={{ background: 'var(--brand)' }} />
        <Trans>More</Trans>
      </div>
    </div>
  )
}
