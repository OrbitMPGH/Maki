import type { MouseEvent } from 'react'
import { UnstyledButton } from '@mantine/core'
import { Link } from 'react-router-dom'
import type { ReadingDaySeriesDto } from '../../../api/stats'
import { Thumb } from '../../../components/ui/Thumb'
import { formatNumber, formatWeekdayDate } from '../../../format'

/**
 * One day as a line: its date, its covers and its figures. A button with `onPress`, a link with `to`,
 * else only a line. Its styles are in styles/day-row.css, which Home loads too.
 */
export function DayRow({
  date,
  figures,
  series = [],
  seriesCount = series.length,
  selected,
  quiet,
  to,
  onPress,
}: {
  date: string
  figures: string
  series?: ReadingDaySeriesDto[]
  seriesCount?: number
  selected?: boolean
  /** Nothing was read, or the day has not come. */
  quiet?: boolean
  to?: string
  onPress?: (e: MouseEvent<HTMLElement>) => void
}) {
  const more = seriesCount - series.length
  const content = (
    <>
      <span className="day-row-date">{formatWeekdayDate(`${date}T00:00:00`)}</span>
      <span className="day-row-covers">
        {series.map((s, i) => (
          <Thumb key={s.seriesId ?? `${s.title}${i}`} src={s.coverUrl} width={34} title={s.title} />
        ))}
        {more > 0 && <span className="day-row-more">+{formatNumber(more)}</span>}
      </span>
      <span className="day-row-figures tnum">{figures}</span>
    </>
  )
  if (to) {
    return (
      <Link to={to} className="day-row" onClick={onPress}>
        {content}
      </Link>
    )
  }
  if (onPress) {
    return (
      <UnstyledButton className="day-row" data-day-row={date} aria-pressed={selected} onClick={onPress}>
        {content}
      </UnstyledButton>
    )
  }
  return (
    <div className="day-row" data-quiet={quiet || undefined}>
      {content}
    </div>
  )
}
