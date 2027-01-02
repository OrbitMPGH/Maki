import { Trans, Plural, Select } from '@lingui/react/macro'
import type { ActivityTotals } from '../../../api/hooks'
import { formatHour, formatPercent, formatTimeSpent } from '../../../format'
import { delta } from '../StatsRange'
import { deltaHasBase } from '../sampleSize'
import { StatsInsight } from '../StatsSection'

/** The opening sentence: how much got read, over how many days, and against last time. */
export function ReadingInsight({
  totals,
  prevTotals,
  primeStartHour,
  hourPending,
}: {
  totals: ActivityTotals
  prevTotals: ActivityTotals | undefined
  primeStartHour: number | null
  /** The hour comes later than the rest and makes the sentence longer, so its room is kept until then. */
  hourPending: boolean
}) {
  if (totals.chaptersRead === 0 && totals.readingSeconds === 0) {
    return null
  }
  // Time without a finished chapter: the full sentence came out as "0 chapters across 0 reading
  // days, most of it after 9:00 AM. Down 100% on the period before."
  if (totals.chaptersRead === 0) {
    const time = formatTimeSpent(totals.readingSeconds)
    return (
      <StatsInsight>
        <Trans>
          <em>{time}</em> of reading<span className="stats-insight-dim">, no chapter finished yet.</span>
        </Trans>
      </StatsInsight>
    )
  }

  const chapters = totals.chaptersRead
  const days = totals.daysActive
  const hour = primeStartHour !== null ? formatHour(primeStartHour) : null

  let kind: 'up' | 'down' | 'flat' | 'none' = 'none'
  let pct = ''
  if (prevTotals && deltaHasBase('chaptersRead', prevTotals.chaptersRead)) {
    const d = delta(chapters, prevTotals.chaptersRead)
    if (d === null) {
      kind = 'none'
    } else {
      const whole = Math.round(Math.abs(d) * 100)
      if (whole === 0) {
        kind = 'flat'
      } else {
        kind = d > 0 ? 'up' : 'down'
        pct = formatPercent(whole / 100)
      }
    }
  }

  const trend = (
    <span className="stats-insight-dim">
      <Select
        value={kind}
        _up={`Up ${pct} on the period before.`}
        _down={`Down ${pct} on the period before.`}
        _flat="About the same as the period before."
        _none=""
        other=""
      />
    </span>
  )

  const sentence = (hour: string | null) =>
    hour !== null ? (
      <Trans>
        <em>
          <Plural value={chapters} one="# chapter" other="# chapters" />
        </em>{' '}
        across <Plural value={days} one="# reading day" other="# reading days" />
        <span className="stats-insight-dim">
          , most of it after <em>{hour}</em>
        </span>
        .{' '}
        {trend}
      </Trans>
    ) : (
      <Trans>
        <em>
          <Plural value={chapters} one="# chapter" other="# chapters" />
        </em>{' '}
        across <Plural value={days} one="# reading day" other="# reading days" />.{' '}
        {trend}
      </Trans>
    )

  return (
    <StatsInsight>
      {hour === null && hourPending ? (
        <span className="stats-insight-hold">
          <span>{sentence(null)}</span>
          <span aria-hidden>{sentence(formatHour(22))}</span>
        </span>
      ) : (
        sentence(hour)
      )}
    </StatsInsight>
  )
}
