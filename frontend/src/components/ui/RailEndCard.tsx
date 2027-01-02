import '../../styles/rails.css'
import type { ReactNode } from 'react'
import { Link } from 'react-router-dom'
import { VisuallyHidden } from '@mantine/core'
import { useLingui } from '@lingui/react/macro'
import { formatNumber } from '../../format'
import { Thumb } from './Thumb'

/** Fewer covers than this and the rail is shorter than a card that offers the rest of it. */
const COVERS = 3
/** A list this long stands in its rail whole, on nearly every screen. */
const IN_VIEW = 6

type Cover = { thumbUrl?: string | null; coverUrl?: string | null; thumbHash?: string | null }

/**
 * The last card of a rail that has a full list behind it, for `Rail`'s `end`. It leads where the
 * "Show all" of the heading leads.
 */
export function RailEndCard({
  of,
  items,
  next,
  count,
  order,
  ...target
}: {
  /** The rail's title, said after the number to a screen reader. */
  of: string
  /** The rail's own titles, whose covers it shows unless `next` holds enough. */
  items: readonly Cover[]
  /** The titles after the rail's last one, where they are at hand. */
  next?: readonly Cover[]
  /** How long the full list is. Only a number that is true; without one the card says "Show all". */
  count?: number | null
  order?: ReactNode
} & ({ to: string; state?: unknown; onClick?: undefined } | { onClick: () => void; to?: undefined })) {
  const { t } = useLingui()
  const covers = (next && next.length >= COVERS ? next : items).slice(0, COVERS)
  if (covers.length < COVERS || (count != null && count <= IN_VIEW)) return null
  const total = count == null ? null : formatNumber(count)
  const body = (
    <>
      <span className="rail-end-covers" aria-hidden>
        {covers.map((c, i) => (
          <Thumb key={i} src={c.thumbUrl ?? c.coverUrl} thumbHash={c.thumbHash} />
        ))}
      </span>
      <span className="rail-end-words">
        <span className="rail-end-count">{total === null ? t`Show all` : t`All ${total}`}</span>
        {order && <span className="rail-end-order">{order}</span>}
      </span>
      <VisuallyHidden>{of}</VisuallyHidden>
    </>
  )
  return target.to !== undefined ? (
    <Link className="rail-end" to={target.to} state={target.state}>
      {body}
    </Link>
  ) : (
    <button type="button" className="rail-end" onClick={target.onClick}>
      {body}
    </button>
  )
}
