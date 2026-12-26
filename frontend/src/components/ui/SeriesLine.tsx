import type { HTMLAttributes, MouseEvent, ReactNode } from 'react'
import { UnstyledButton } from '@mantine/core'
import { Link } from 'react-router-dom'
import { MetaList } from './MetaList'
import { Thumb, type ThumbSize } from './Thumb'

type SeriesLineProps = Omit<HTMLAttributes<HTMLDivElement>, 'title'> & {
  /**
   * - `sm`: 24px cover, for ranked lists, menus and search
   * - `md`: 32px cover, for tables and lists
   * - `lg`: 48px cover, for something to decide (a request, a match, a proposal)
   */
  size?: ThumbSize
  title: ReactNode
  /** A line over the title, for where a match comes from when that is the first thing to know. */
  above?: ReactNode
  /** One chip after the title: the tracker a match is for. */
  beside?: ReactNode
  /** Lines the title may take. One in `sm`, otherwise two. */
  titleLines?: 1 | 2
  /** Null draws the brand tile. Left out, there is no cover at all. */
  coverUrl?: string | null
  /** Drawn in the cover's place: a notification's icon or badge. */
  visual?: ReactNode
  /** The series in the library. The line links to it, and its cover flies into the page. */
  seriesId?: number | null
  /** Where the line leads when that isn't the series page itself. */
  to?: string
  /** False for a line that is no link: inside a button, or while rows are being selected. */
  link?: boolean
  /** Makes the line a button instead of a link. */
  onOpen?: () => void
  /** Names that button when the title alone doesn't say what it does. */
  openLabel?: string
  /** The link was followed, in this tab or in another one. */
  onFollow?: (elsewhere: boolean) => void
  /** Before the cover: a rank, a tick box, an icon. */
  lead?: ReactNode
  /** Short facts under the title, separated like every MetaList. */
  meta?: ReactNode[]
  /** Lines the facts may take before they are cut. */
  metaLines?: 1 | 2 | 'all'
  /** One more fact after those, which is never cut. */
  keep?: ReactNode
  /** Beside the facts, or on a line of their own in `lg`. */
  pills?: ReactNode
  bar?: ReactNode
  /** The far end: a time, a number, buttons. */
  end?: ReactNode
  /** More lines under the facts, a note for example. */
  children?: ReactNode
}

/**
 * A series in a list: its cover, its title and the facts about it. The whole line is one link, laid
 * over it from the title, so buttons and links inside stay controls of their own.
 */
export function SeriesLine({
  size = 'md',
  title,
  above,
  beside,
  titleLines = size === 'sm' ? 1 : 2,
  coverUrl,
  visual,
  seriesId,
  to = seriesId != null ? `/series/${seriesId}` : undefined,
  link = true,
  onOpen,
  openLabel,
  onFollow,
  lead,
  meta,
  metaLines = 1,
  keep,
  pills,
  bar,
  end,
  children,
  className,
  ...rest
}: SeriesLineProps) {
  const name = (
    <span className="series-title" data-lines={titleLines === 1 ? 1 : undefined}>
      {title}
    </span>
  )
  const pressable = link && (onOpen !== undefined || to !== undefined)
  const pillRow = pills ? <div className="series-line-pills">{pills}</div> : null
  const hasMeta = meta?.some((item) => item !== null && item !== undefined && item !== false && item !== '')
  const inlinePills = size === 'lg' ? null : pillRow

  const heading = !pressable ? (
    name
  ) : onOpen ? (
    <UnstyledButton className="series-line-link" onClick={onOpen} aria-label={openLabel}>
      {name}
    </UnstyledButton>
  ) : (
    <Link
      to={to!}
      className="series-line-link"
      onClick={onFollow && ((e: MouseEvent) => onFollow(e.ctrlKey || e.metaKey || e.shiftKey))}
      onAuxClick={onFollow && ((e: MouseEvent) => e.button === 1 && onFollow(true))}
    >
      {name}
    </Link>
  )

  return (
    <div
      {...rest}
      className={className ? `series-line ${className}` : 'series-line'}
      data-size={size}
      data-link={pressable || undefined}
      data-tall={(size === 'lg' && Boolean(children)) || undefined}
    >
      {lead && <div className="series-line-lead">{lead}</div>}
      {visual ??
        (coverUrl !== undefined && (
          <Thumb src={coverUrl} size={size} aria-hidden data-series-cover={seriesId ?? undefined} />
        ))}
      <div className="series-line-text">
        {above && <div className="series-line-above">{above}</div>}
        {beside ? (
          <div className="series-line-heading">
            {heading}
            {beside}
          </div>
        ) : (
          heading
        )}
        {(hasMeta || keep || inlinePills) && (
          <div className="series-line-facts">
            {hasMeta && (
              <div className="series-line-meta" data-lines={metaLines === 1 ? undefined : metaLines}>
                <MetaList inline items={meta!} />
              </div>
            )}
            {keep && <span className="series-line-keep">{keep}</span>}
            {inlinePills}
          </div>
        )}
        {size === 'lg' && pillRow}
        {bar && <div className="series-line-bar">{bar}</div>}
        {children}
      </div>
      {end && <div className="series-line-end">{end}</div>}
    </div>
  )
}
