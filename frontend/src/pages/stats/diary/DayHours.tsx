import { useLingui } from '@lingui/react/macro'
import { useMediaQuery } from '@mantine/hooks'
import { formatHour, formatList } from '../../../format'

/** A day's reading time by the hour. Nothing when none of it was timed. */
export function DayHours({ hours }: { hours: number[] }) {
  const { t } = useLingui()
  // As in HourMatrix: the bars are too thin to press one by one, so there the whole chart says its hours.
  const slim = useMediaQuery('(max-width: 36em)', false, { getInitialValueInEffect: false })
  const most = Math.max(0, ...hours)
  if (most === 0) return null
  const tips = hours.map((seconds, hour) => {
    if (seconds === 0) return undefined
    const hourLabel = formatHour(hour)
    const minutes = Math.max(1, Math.round(seconds / 60))
    return t`${hourLabel} ${minutes} min`
  })
  const list = formatList(tips.filter((tip) => tip !== undefined))
  return (
    <div className="diary-hours">
      <div className="diary-hours-bars" role="img" aria-label={t`Reading time by hour: ${list}`} data-tip={slim ? list : undefined}>
        {hours.map((seconds, hour) => (
          <span key={hour} className="diary-hour" data-tip={slim ? undefined : tips[hour]}>
            {seconds > 0 && <span style={{ height: `${(seconds / most) * 100}%` }} />}
          </span>
        ))}
      </div>
      <div className="diary-hours-axis" aria-hidden>
        {[0, 6, 12, 18].map((hour) => (
          <span key={hour}>{formatHour(hour)}</span>
        ))}
      </div>
    </div>
  )
}
