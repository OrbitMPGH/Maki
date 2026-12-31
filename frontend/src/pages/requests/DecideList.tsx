import { useLayoutEffect, useRef, useState, type RefObject } from 'react'
import { useLingui } from '@lingui/react/macro'
import type { SeriesRequest } from '../../api/requests'
import { EmptyState } from '../../components/ui/EmptyState'
import { Reflow } from '../../components/ui/Reflow'
import { usePhoneWidth } from '../../lib/phoneWidth'
import { useLastExit } from '../../lib/reflow'
import { AnsweredLine } from './AnsweredLine'
import type { Answer } from './decide'
import { DecideCard } from './DecideCard'

/** Up to this many cards show the start of their synopsis, unless on a phone. */
const ROOMY = 3

/** Where the focus goes once the card of `id` has folded, or is back. */
export interface FocusPlan {
  id: number
  to: 'next' | 'card'
}

/** The button to decide with, or the first one that works when that one waits for a folder. */
function focusIn(item: Element | undefined): boolean {
  const control =
    item?.querySelector<HTMLElement>('[data-reflow-focus]:not(:disabled)') ??
    item?.querySelector<HTMLElement>('.requests-decide button:not(:disabled)')
  control?.focus({ preventScroll: true })
  return control != null
}

/** To decide: a card per request, and a line for each one answered on this visit. */
export function DecideList({
  items,
  requests,
  answers,
  missing,
  pointed,
  undoing,
  plan,
  onHold,
  onAnswer,
  onRemove,
  onUndo,
}: {
  items: SeriesRequest[]
  requests: SeriesRequest[]
  answers: ReadonlyMap<number, Answer>
  missing: Record<string, number> | undefined
  pointed: number | null
  undoing: number | null
  plan: RefObject<FocusPlan | null>
  onHold: (id: number, held: boolean) => void
  onAnswer: (answer: Answer, focusWasHere: boolean) => void
  onRemove: (request: SeriesRequest) => void
  onUndo: (id: number) => void
}) {
  const { t } = useLingui()
  const root = useRef<HTMLDivElement>(null)
  // As it was on arrival, so no text folds away under the reader.
  const phone = usePhoneWidth()
  const [folded] = useState(phone || items.length > ROOMY)
  const standing = useLastExit(items.length)

  useLayoutEffect(() => {
    const wanted = plan.current
    if (!wanted || !root.current) return
    const line = root.current.querySelector<HTMLElement>(`[data-answer="${wanted.id}"]`)
    const card = root.current.querySelector(`[data-request="${wanted.id}"]`)
    if (wanted.to === 'card' ? !card : !line) return
    plan.current = null
    if (wanted.to === 'card') {
      focusIn(card!)
      return
    }
    const all = [...root.current.querySelectorAll('[data-request], [data-answer]')]
    const at = all.indexOf(line!)
    const others = [...all.slice(at + 1), ...all.slice(0, at).reverse()].filter((el) => el.matches('[data-request]'))
    if (!others.some(focusIn)) line!.focus({ preventScroll: true })
  })

  if (!standing) return <EmptyState compact framed mood="pleased" title={t`Nothing to decide`} />
  return (
    <div ref={root} className="requests-cards">
      <Reflow within={root} kind="card">
        {items.map((r) => {
          const answer = answers.get(r.id)
          return answer ? (
            <AnsweredLine
              key={`answer:${r.id}`}
              answer={answer}
              now={requests.find((other) => other.id === r.id)}
              undoing={undoing === r.id}
              onUndo={() => onUndo(r.id)}
            />
          ) : (
            <DecideCard
              key={r.id}
              request={r}
              missing={missing?.[r.id]}
              folded={folded}
              pointed={pointed === r.id}
              onHold={onHold}
              onAnswer={onAnswer}
              onRemove={onRemove}
            />
          )
        })}
      </Reflow>
    </div>
  )
}
