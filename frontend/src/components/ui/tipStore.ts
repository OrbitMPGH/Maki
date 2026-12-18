import type { ReactNode } from 'react'

export type TipSide = 'top' | 'bottom' | 'left' | 'right'

/** What a `<Tooltip>` registers: TipLayer reads it when its target is reached, and never mounts anything per target. */
export interface TipEntry {
  /** A factory is called only when the tip shows, so rich content stays unrendered at rest. */
  label: ReactNode | (() => ReactNode)
  hover: boolean
  focus: boolean
  /** `auto`: a tap shows the tip on a badge or a disabled control, never on a control that acts. */
  touch: boolean | 'auto'
  openDelay: number
  side: TipSide
  maxWidth?: number | string
  /** The target already carries its own description (HoverTooltip's hidden text), so the bubble does not add one. */
  describedAtRest: boolean
}

/** Set on a Tooltip's target node, naming its entry. The attribute is how the delegated listeners find it. */
export const TIP_KEY_ATTR = 'data-tip-key'
export const TIP_TARGET = '[data-tip], [data-tip-key]'

const entries = new Map<string, TipEntry>()

interface Controller {
  /** Re-render the bubble when the entry it shows has changed. */
  refresh(key: string): void
  /** A controlled `opened`: show this target's tip regardless of the pointer, until released. */
  force(key: string, el: Element): void
  release(key: string): void
  /** The entry's Tooltip unmounted or was disabled; close it if it is the one showing. */
  drop(key: string): void
}

let controller: Controller | null = null
/** A controlled tip opened before TipLayer mounted (its effects run after the page's own), shown once it does. */
let pendingForce: { key: string; el: Element } | null = null

export const tipStore = {
  get: (key: string) => entries.get(key),
  set(key: string, entry: TipEntry) {
    entries.set(key, entry)
    controller?.refresh(key)
  },
  delete(key: string) {
    entries.delete(key)
    if (pendingForce?.key === key) pendingForce = null
    controller?.drop(key)
  },
  force(key: string, el: Element) {
    if (controller) controller.force(key, el)
    else pendingForce = { key, el }
  },
  release(key: string) {
    if (pendingForce?.key === key) pendingForce = null
    controller?.release(key)
  },
  /** Only one TipLayer drives the bubble; a second one mounted (a story inside the app shell) stays idle. */
  claim(c: Controller): (() => void) | null {
    if (controller) return null
    controller = c
    if (pendingForce) {
      const { key, el } = pendingForce
      pendingForce = null
      if (entries.has(key) && el.isConnected) c.force(key, el)
    }
    return () => {
      if (controller === c) controller = null
    }
  },
}

export function labelOf(entry: TipEntry): ReactNode {
  return typeof entry.label === 'function' ? entry.label() : entry.label
}
