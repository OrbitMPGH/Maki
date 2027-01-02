import { createContext, useLayoutEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import { flushSync } from 'react-dom'
import '../../styles/work-columns.css'

export interface WorkColumnsPlace {
  /** The two columns fit side by side. Null until it is known, which is before the first paint. */
  beside: boolean | null
  /** Where an open `DetailPane` stands beside the list. */
  slot: HTMLElement | null
}

/** Outside of `WorkColumns` nothing fits beside. */
export const WorkColumnsContext = createContext<WorkColumnsPlace>({ beside: false, slot: null })

/**
 * A page's list or main work, with a side column for what else there is to see. They stand beside each other
 * once the page is wide enough (`work-columns.css`), otherwise the side column stands below. With nothing in
 * `side` the main column takes the whole width.
 *
 * A `DetailPane` anywhere inside takes the side column's place while it is open.
 */
export function WorkColumns({ side, children }: { side?: ReactNode; children: ReactNode }) {
  const root = useRef<HTMLDivElement>(null)
  const probe = useRef<HTMLSpanElement>(null)
  const [beside, setBeside] = useState<boolean | null>(null)
  const [slot, setSlot] = useState<HTMLElement | null>(null)

  // The stylesheet decides and this reads its answer, so the columns and the pane never disagree.
  useLayoutEffect(() => {
    const el = probe.current
    if (!el) return
    // In a tab that is hidden there is no width to read: what it was still holds.
    const read = () => {
      if (root.current?.getClientRects().length) setBeside(el.offsetWidth > 0)
    }
    read()
    const observer = new ResizeObserver(() => flushSync(read))
    observer.observe(el)
    return () => observer.disconnect()
  }, [])

  const place = useMemo(() => ({ beside, slot }), [beside, slot])
  return (
    <WorkColumnsContext.Provider value={place}>
      <div ref={root} className="work-columns" data-beside={beside || undefined}>
        <div className="work-columns-measure" aria-hidden>
          <span ref={probe} className="work-columns-probe" />
        </div>
        <div className="work-columns-main">{children}</div>
        <div className="work-columns-side">{side}</div>
        <div ref={setSlot} className="work-columns-pane" />
      </div>
    </WorkColumnsContext.Provider>
  )
}
