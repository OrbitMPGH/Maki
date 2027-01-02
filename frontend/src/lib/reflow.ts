import { useEffect, useState } from 'react'
import { reduceMotion } from './a11yPrefs'
import { DUR, pacedMs } from './motion'

/**
 * What the user just took out of a list or brought back. Whoever does it says so here, and each list
 * that holds the item (`components/ui/Reflow`) then moves for it. A list that sorts, filters or
 * refetches says nothing, and nothing moves.
 */
export interface ReflowMark {
  kind: 'leave' | 'return'
  /** Point at the item once it is back. */
  tint: boolean
  at: number
}

/** Long enough for a slow server and the refetch after it. */
const MARK_MS = 30_000

const marks = new Map<string, ReflowMark>()

export const isFresh = (found: ReflowMark) => performance.now() - found.at <= MARK_MS

function mark(ids: readonly string[], kind: ReflowMark['kind'], tint: boolean) {
  const at = performance.now()
  for (const [id, old] of marks) if (!isFresh(old)) marks.delete(id)
  for (const id of ids) marks.set(id, { kind, tint, at })
}

/** Call before the change that takes these out. Ids are `<kind>:<id>`, as in `data-reflow`. */
export const willLeave = (...ids: string[]) => mark(ids, 'leave', false)

/** Call before the change that brings these back. */
export const willReturn = (...ids: string[]) => mark(ids, 'return', true)

/** The change failed or never came, so a later one must not pass for it. */
export const forget = (...ids: string[]) => {
  for (const id of ids) marks.delete(id)
}

export function markOf(id: string): ReflowMark | undefined {
  const found = marks.get(id)
  return found && isFresh(found) ? found : undefined
}

/** For Storybook, whose stories follow each other on one page within `MARK_MS`. */
export const forgetAll = () => marks.clear()

/** Whether any mark could concern a list that shows these. */
export function marksPending(kind?: ReflowMark['kind']): boolean {
  for (const found of marks.values()) {
    if ((!kind || found.kind === kind) && isFresh(found)) return true
  }
  return false
}

/**
 * Whether a list that turns into something else when it empties should still be there: true while it
 * has items, and for as long as the last one takes to leave.
 */
export function useLastExit(count: number, live = false): boolean {
  const [last, setLast] = useState(count)
  const [leaving, setLeaving] = useState(false)
  if (last !== count) {
    setLast(count)
    setLeaving(count === 0 && (live || marksPending('leave')) && !reduceMotion())
  }
  useEffect(() => {
    if (!leaving) return
    const timer = setTimeout(() => setLeaving(false), pacedMs(DUR.fast))
    return () => clearTimeout(timer)
  }, [leaving])
  return count > 0 || leaving
}
