import '../../styles/page-bar.css'
import { Skeleton } from '@mantine/core'
import { Panel } from '../ui/Panel'
import { Thumb } from '../ui/Thumb'

/** Enough for a tall window. What doesn't fit is cut off. */
const ROWS = 28

/**
 * Stands in for the series page while a link to its chapters works out where the list opens: the page bar,
 * the pinned toolbar and rows, where they will be once the list is at its place. It goes first in the frame,
 * whose `data-opening` hides the rest of the page. That is laid out all the same, so the place can be measured.
 */
export function ChaptersOpening({ title, cover }: { title?: string | null; cover?: string | null }) {
  return (
    <div className="page-bar chapters-opening" aria-hidden inert>
      <div className="page-bar-box" data-shown data-still>
        <div className="page-bar-row">
          {title ? (
            <span className="page-bar-lead">
              <Thumb src={cover} size="sm" />
              <span className="page-bar-title">{title}</span>
            </span>
          ) : (
            <Skeleton h={14} w={200} />
          )}
        </div>
      </div>
      <div className="chapters-opening-list">
        <Skeleton h={36} radius="sm" />
        <Panel p={0}>
          {Array.from({ length: ROWS }, (_, i) => (
            <div key={i} className="chapters-opening-row">
              <Skeleton h={14} w={78} />
              <Skeleton h={10} w={`${30 + ((i * 7) % 5) * 6}%`} />
            </div>
          ))}
        </Panel>
      </div>
    </div>
  )
}
