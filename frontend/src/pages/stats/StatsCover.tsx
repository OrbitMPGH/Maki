import type { MouseEvent, ReactNode } from 'react'
import { Loader, UnstyledButton, VisuallyHidden } from '@mantine/core'
import { Link } from 'react-router-dom'
import { ProgressBar } from '../../components/ui/ProgressBar'
import { coverSrcSet } from '../../lib/coverSrcSet'
import { coverWaitStyle } from '../../lib/thumbhash'
import { fadeInImage } from '../../lib/useImageReveal'

type Target =
  | { to: string; onClick?: (e: MouseEvent) => void; onPress?: undefined }
  | { to?: undefined; onClick?: undefined; onPress?: () => void }

export type StatsCoverProps = Target & {
  /** Null for a series that is gone or out of reach. */
  seriesId?: number | null
  /** The first line, unless `big` takes its place. Always the first thing a screen reader hears. */
  title: string
  coverUrl: string | null
  /** A figure in the place of the title, in larger type: "1h 40m". */
  big?: ReactNode
  small?: ReactNode
  /** Beside `small`, at the far side of the line: the time next to the chapters. */
  end?: ReactNode
  /** Read of all there is. */
  bar?: { value: number; max: number }
  /** Place in a ranking, top left. */
  rank?: number
  /** Top right: a `cover-badge`, for example. */
  corner?: ReactNode
  /** The width it is drawn at, for the browser's choice of file. */
  sizes?: string
  /** Said on hover and focus, for a cover whose foot doesn't name the series or where a press leads. */
  tip?: string
  /** Pressed, and where it leads isn't known yet. */
  waiting?: boolean
}

/**
 * One cover with its scrim and a foot of one or two lines, for the shelves of Stats. It fills its
 * container and its type grows with it. A link with `to`, a button with `onPress`, else only a picture.
 */
export function StatsCover({
  seriesId,
  title,
  coverUrl,
  big,
  small,
  end,
  bar,
  rank,
  corner,
  sizes = '160px',
  tip,
  waiting,
  to,
  onClick,
  onPress,
}: StatsCoverProps) {
  const poster = (
    <div className="cover-poster" data-series-cover={seriesId ?? undefined} style={coverWaitStyle(coverUrl)}>
      {coverUrl ? (
        <img
          {...fadeInImage}
          src={coverUrl}
          srcSet={coverSrcSet(coverUrl)}
          sizes={sizes}
          alt=""
          loading="lazy"
          decoding="async"
        />
      ) : (
        <div className="cover-placeholder" aria-hidden>
          {title}
        </div>
      )}
      <div className="cover-scrim" />
      <div className="cover-meta">
        {big !== undefined && <VisuallyHidden>{title}</VisuallyHidden>}
        <span
          className={big === undefined ? 'cover-title' : 'cover-title stats-cover-big'}
          title={tip ? undefined : title}
        >
          {big ?? title}
        </span>
        {small && (
          <div className={end ? 'cover-row stats-cover-foot' : 'cover-row'}>
            <span>{small}</span>
            {end && <span>{end}</span>}
          </div>
        )}
        {bar && (
          <div className="cover-bar-hit">
            <ProgressBar kind="read" value={bar.value} max={bar.max} className="cover-bar" />
          </div>
        )}
      </div>
      {(rank !== undefined || corner) && (
        <div className="cover-corners">
          {rank !== undefined && (
            <div className="cover-corner cover-corner-left">
              <span className="cover-badge tnum">{rank}</span>
            </div>
          )}
          {corner && <div className="cover-corner cover-corner-right">{corner}</div>}
        </div>
      )}
      {waiting && (
        <span className="stats-cover-wait">
          <Loader size="sm" color="var(--on-art-ink)" />
        </span>
      )}
    </div>
  )

  if (to !== undefined) {
    return (
      <Link to={to} className="cover-card" onClick={onClick} data-tip={tip} aria-busy={waiting || undefined}>
        {poster}
      </Link>
    )
  }
  if (onPress) {
    return (
      <UnstyledButton className="cover-card stats-cover-button" onClick={onPress} data-tip={tip}>
        {poster}
      </UnstyledButton>
    )
  }
  return (
    <div className="cover-card" data-still data-tip={tip}>
      {poster}
    </div>
  )
}
