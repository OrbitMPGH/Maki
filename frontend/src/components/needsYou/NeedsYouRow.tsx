import '../../styles/needs-you.css'
import { useId, type ReactNode } from 'react'
import { Button } from '@mantine/core'
import { Link } from 'react-router-dom'
import type { Icon } from '../../lib/icons'
import { useCutTip } from '../settings/useCutTip'
import { Thumb } from '../ui/Thumb'

export interface NeedsYouRowProps {
  icon: Icon
  /** 'danger' = blocked, 'warn' = waits for you, 'neutral' = clears by itself. */
  tone: 'danger' | 'warn' | 'neutral'
  /** Up to three covers in place of the icon tile. */
  covers?: { seriesId: number | null; title: string; coverUrl: string | null }[]
  title: ReactNode
  /** One line: what follows from it, or since when. */
  reason?: ReactNode
  /** The fix, named after what it does. */
  action?: { label: string; onClick?: () => void; to?: string; loading?: boolean }
  second?: { label: string; onClick?: () => void; to?: string; loading?: boolean }
  /** At the far end, after the buttons: Health's Hide. */
  end?: ReactNode
  /** Under the row, across its width: Health's list of affected series. */
  below?: ReactNode
  /** `needs:<entry id>`, for Reflow. */
  reflowId: string
}

/** One thing that is stuck, with the button that fixes it. Stands in an element with `role="list"`. */
export function NeedsYouRow({
  icon: RowIcon,
  tone,
  covers,
  title,
  reason,
  action,
  second,
  end,
  below,
  reflowId,
}: NeedsYouRowProps) {
  const titleId = useId()
  const titleRef = useCutTip<HTMLDivElement>(undefined)
  const reasonRef = useCutTip<HTMLDivElement>(undefined)

  const button = (entry: NonNullable<NeedsYouRowProps['action']>, main: boolean) => {
    const look = {
      size: 'xs',
      variant: main ? 'light' : 'subtle',
      className: 'needs-row-button',
      // Several rows can have the same button, so it says which one it is for.
      'aria-describedby': titleId,
    } as const
    return entry.to ? (
      <Button {...look} component={Link} to={entry.to}>
        {entry.label}
      </Button>
    ) : (
      <Button {...look} onClick={entry.onClick} loading={entry.loading}>
        {entry.label}
      </Button>
    )
  }

  return (
    <div role="listitem" className="needs-row" data-reflow={reflowId} data-tone={tone}>
      <div className="needs-row-line">
        {covers && covers.length > 0 ? (
          <span className="needs-row-covers" aria-hidden>
            {covers.slice(0, 3).map((cover, index) => (
              <Thumb key={cover.seriesId ?? `${cover.title}-${index}`} src={cover.coverUrl} />
            ))}
          </span>
        ) : (
          <span className="needs-row-tile" aria-hidden>
            <RowIcon size={18} />
          </span>
        )}
        <div className="needs-row-text">
          <div className="needs-row-title" id={titleId} ref={titleRef}>
            {title}
          </div>
          {reason && (
            <div className="needs-row-reason" ref={reasonRef}>
              {reason}
            </div>
          )}
        </div>
        {(action || second) && (
          <div className="needs-row-buttons">
            {action && button(action, true)}
            {second && button(second, false)}
          </div>
        )}
        {end && <div className="needs-row-end">{end}</div>}
      </div>
      {below}
    </div>
  )
}
