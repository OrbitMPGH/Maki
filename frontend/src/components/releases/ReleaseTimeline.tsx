import type { CSSProperties } from 'react'
import { plural } from '@lingui/core/macro'
import { useLingui } from '@lingui/react/macro'
import { confidenceLevel, type ReleaseDayDto, type ReleaseOutlookDto } from '../../api/releases'
import { formatDecimal, formatRecentDate, formatShortDayRange, windowDay } from '../../format'
import { NARROWEST, WIDE, releaseTimeline } from './timelineLayout'

const at = (place: number) => ({ '--at': `${place * 100}%` }) as CSSProperties

/**
 * A series' last release days as dots on a line to scale, with today and what is expected. One
 * picture with one sentence for a screen reader; the panel's own lines say the rest.
 */
export function ReleaseTimeline({ outlook }: { outlook: ReleaseOutlookDto }) {
  const { t } = useLingui()
  const words = {
    today: t`Today`,
    chapter: (label: string) => {
      const number = formatDecimal(Number(label))
      return t`Ch. ${number}`
    },
    span: formatShortDayRange,
  }
  const now = Date.now()
  const line = releaseTimeline(outlook, words, now, NARROWEST)
  const wide = releaseTimeline(outlook, words, now, WIDE)
  if (!line || !wide) return null
  const fits = [
    { fit: 'narrow', ...line },
    { fit: 'wide', ...wide },
  ]
  const first = formatRecentDate(windowDay(line.dots[0].release.at))
  const last = formatRecentDate(windowDay(line.dots[line.dots.length - 1].release.at))
  const shown = line.dots.length
  const name =
    shown === 1
      ? t`Release days: one, on ${first}.`
      : plural(shown, { one: `Release days: # from ${first} to ${last}.`, other: `Release days: # from ${first} to ${last}.` })
  const tipFor = ({ at: day, label, chapters }: ReleaseDayDto) => {
    const date = formatRecentDate(windowDay(day))
    const number = label === null ? null : formatDecimal(Number(label))
    if (chapters > 1) {
      return plural(chapters, { one: `${date}: # chapter`, other: `${date}: # chapters` })
    }
    return number === null ? date : t`${date}: Ch. ${number}`
  }

  return (
    <div className="release-line" role="img" aria-label={name}>
      <div className="release-line-track">
        {fits.map(({ fit, marks }) =>
          marks.map((mark) => <span key={`${fit}-${mark}`} className="release-line-mark" data-fit={fit} style={at(mark)} />),
        )}
        {line.span && (
          <span
            className="release-line-span"
            data-level={confidenceLevel(outlook.confidence)}
            style={{ ...at(line.span.at), '--len': `${line.span.width * 100}%` } as CSSProperties}
          />
        )}
        {line.dots.map((dot) => (
          <span key={dot.release.at} className="release-line-dot" style={at(dot.at)} data-tip={tipFor(dot.release)} />
        ))}
        <span className="release-line-today" style={at(line.today)} />
        {line.announced !== null && <span className="release-line-announced" style={at(line.announced)} />}
      </div>
      {fits.map(({ fit, labels }) => (
        <div key={fit} className="release-line-labels" data-fit={fit}>
          {labels.map((label) => (
            <span key={`${label.kind}-${label.at}`} data-kind={label.kind} data-align={label.align} style={at(label.at)}>
              {label.text}
            </span>
          ))}
        </div>
      ))}
    </div>
  )
}
