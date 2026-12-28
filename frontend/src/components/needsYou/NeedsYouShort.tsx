import '../../styles/needs-you.css'
import { useRef, type MouseEvent } from 'react'
import type { NeedsYouAction, NeedsYouEntry } from '../../api/needsYou'
import { Reflow } from '../ui/Reflow'
import { describeNeedsYou } from './describe'
import { NeedsYouRow } from './NeedsYouRow'
import { needsRowId, type useNeedsYouActions } from './useNeedsYouActions'
import { useNeedsYouWords } from './useNeedsYouWords'

const MOST = 2

/** These open a window, which would stand behind the panel. */
const OPENS_A_WINDOW: NeedsYouAction['code'][] = ['queue.reviewImport', 'queue.removeFailed']

/**
 * The worst two of what is stuck, for the panels under the header's icons: the rows of `NeedsYouGroup` with their
 * first button. `actions` is the caller's, because its windows have to outlive the panel.
 */
export function NeedsYouShort({
  entries,
  actions: { run, running },
  onLeave,
}: {
  entries: NeedsYouEntry[]
  actions: Pick<ReturnType<typeof useNeedsYouActions>, 'run' | 'running'>
  /** A button leads somewhere else, so the panel has to close. */
  onLeave: () => void
}) {
  const words = useNeedsYouWords()
  const ref = useRef<HTMLDivElement>(null)
  const shown = entries.slice(0, MOST)
  const leave = (event: MouseEvent) => {
    if ((event.target as Element).closest('a')) onLeave()
  }
  return (
    <div ref={ref} className="needs-short" onClick={leave}>
      <Reflow within={ref} kind="row" order={shown.map((entry) => entry.id).join(' ')}>
        <div role="list">
          {shown.map((entry) => {
            const text = describeNeedsYou(entry, words)
            const [first] = text.buttons
            const call = first?.action
            const press = () => {
              if (OPENS_A_WINDOW.includes(call.code)) onLeave()
              run(entry, call, text.title)
            }
            return (
              <NeedsYouRow
                key={entry.id}
                reflowId={needsRowId(entry)}
                icon={text.icon}
                tone={text.tone}
                covers={text.covers ? entry.examples.slice(0, 1) : undefined}
                title={text.title}
                reason={text.reason}
                action={
                  first &&
                  (call.code === 'open'
                    ? { label: first.label, to: call.args.path }
                    : { label: first.label, onClick: press, loading: running(entry, call) })
                }
              />
            )
          })}
        </div>
      </Reflow>
    </div>
  )
}
