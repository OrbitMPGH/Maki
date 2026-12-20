import type { ReactNode } from 'react'

export type TipSide = 'top' | 'bottom' | 'left' | 'right'
export interface TipEntry {
  label: ReactNode | (() => ReactNode); hover: boolean; focus: boolean; touch: boolean | 'auto'; openDelay: number; side: TipSide;
  maxWidth?: number | string; describedAtRest: boolean;
}
export const TIP_KEY_ATTR = 'data-tip-key'
export const TIP_TARGET = '[data-tip], [data-tip-key]'
const entries = new Map<string, TipEntry>()
interface Controller { refresh(key: string): void; force(key: string, el: Element): void; release(key: string): void; drop(key: string): void }
let controller: Controller | null = null
let pendingForce: { key: string; el: Element } | null = null
export const tipStore = {
  get: (key: string) => entries.get(key),
  set(key: string, entry: TipEntry) { entries.set(key, entry); controller?.refresh(key) },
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
  claim(c: Controller): (() => void) | null {
    if (controller) return null
    controller = c
    if (pendingForce) {
      const { key, el } = pendingForce
      pendingForce = null
      if (entries.has(key) && el.isConnected) c.force(key, el)
    }
    return () => { if (controller === c) controller = null }
  },
}

export function labelOf(entry: TipEntry): ReactNode { return typeof entry.label === 'function' ? entry.label() : entry.label }
