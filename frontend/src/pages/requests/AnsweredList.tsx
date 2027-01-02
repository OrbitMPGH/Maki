import { useRef } from 'react'
import type { SeriesRequest } from '../../api/requests'
import { EmptyState } from '../../components/ui/EmptyState'
import { Reflow } from '../../components/ui/Reflow'
import { useLastExit } from '../../lib/reflow'
import { AnsweredRow } from './AnsweredRow'

/** On their way, and Done. */
export function AnsweredList({
  items,
  empty,
  onItsWay,
  pointed,
  busy,
  onDecideNow,
  onRemove,
}: {
  items: SeriesRequest[]
  /** What it says when there are none. */
  empty: string
  onItsWay: boolean
  pointed: number | null
  /** The request something is being done with. */
  busy: number | null
  onDecideNow: (request: SeriesRequest) => void
  onRemove: (request: SeriesRequest) => void
}) {
  const root = useRef<HTMLDivElement>(null)
  if (!useLastExit(items.length)) return <EmptyState compact framed mood="asleep" title={empty} />
  return (
    <div ref={root} className="requests-rows">
      <Reflow within={root} kind="row">
        {items.map((r) => (
          <AnsweredRow
            key={r.id}
            request={r}
            onItsWay={onItsWay}
            pointed={pointed === r.id}
            busy={busy === r.id}
            onDecideNow={onDecideNow}
            onRemove={onRemove}
          />
        ))}
      </Reflow>
    </div>
  )
}
