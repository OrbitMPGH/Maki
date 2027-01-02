import { Plural, Trans, useLingui } from '@lingui/react/macro'
import type { SeriesEnding, SeriesReadSpan } from '../../api/types'
import { formatRecentDate, formatTimeSpent } from '../../format'

const DAY = 24 * 60 * 60 * 1000

const midnight = (value: string) => {
  const date = new Date(value)
  return Date.UTC(date.getFullYear(), date.getMonth(), date.getDate())
}

/** Whole days from one date to the other as the reader's calendar has them. At least one. */
export function daysBetween({ startedAt, finishedAt }: SeriesReadSpan): number {
  return Math.max(1, Math.round((midnight(finishedAt) - midnight(startedAt)) / DAY))
}

/** How long a finished series took. Only what Maki saw: nothing when it was read elsewhere or marked by hand. */
export function FinishedFigures({ ending }: { ending: SeriesEnding }) {
  const { seconds, sittings, last } = ending
  if (seconds === null && last === null) return null
  const days = last && daysBetween(last)
  return (
    <div className="finish-figures">
      {seconds !== null && (
        <div>
          <span className="figure">{formatTimeSpent(seconds)}</span>
          <span>
            {sittings !== null ? (
              <Plural value={sittings} one="in # sitting" other="in # sittings" />
            ) : (
              <Trans>of reading</Trans>
            )}
          </span>
        </div>
      )}
      {days !== null && (
        <div>
          <span className="figure">
            <Plural value={days} one="# day" other="# days" />
          </span>
          <span>
            <Trans>start to end</Trans>
          </span>
        </div>
      )}
    </div>
  )
}

/** The panel's last line: when this reading began and ended, and under it the first one. */
export function ReadingSpans({ ending }: { ending: SeriesEnding }) {
  const { t } = useLingui()
  const { last, first, reread } = ending
  if (!last && !first && !reread) return null
  const started = last ? formatRecentDate(last.startedAt) : reread ? formatRecentDate(reread.startedAt) : null
  const finished = last && formatRecentDate(last.finishedAt)
  const firstFrom = first && formatRecentDate(first.startedAt)
  const firstTo = first && formatRecentDate(first.finishedAt)
  return (
    <div className="series-progress-foot">
      {started && <span>{t`Started ${started}`}</span>}
      {finished && <span>{t`Finished ${finished}`}</span>}
      {first && <span className="series-first-read">{t`First read ${firstFrom} to ${firstTo}`}</span>}
    </div>
  )
}
