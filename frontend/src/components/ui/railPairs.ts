import { createContext, useContext, useLayoutEffect, useRef, useState } from 'react'
import { useMediaQuery } from '@mantine/hooks'

/**
 * What a section holds, for the question which two share a row. `null`: not known yet. A section that
 * is no rail (a chart, theme cards, an empty state) has no entry at all and always stands alone.
 */
export interface Held {
  count: number | null
  /** Good for one side only: tickets can lead a row but not follow, a rail with its own seeds the other way round. */
  only?: 'first' | 'second'
  /** Reads it again as the page is left, for a rail whose answer does not draw the page again. */
  again?: () => Held | undefined
}
export type HeldBySection = Record<string, Held | undefined>

export type PairRole =
  | 'first'
  | 'second'
  /** Holds nothing and stands between the two, so it must not end their row. */
  | 'between'

/** A rail with this many titles or fewer leaves most of its row empty. */
export const SHORT_RAIL = 2

/**
 * Which sections share a row, from what each holds: one with one or two titles and the rail after it.
 * Sections that hold nothing are passed over. Of three short ones the first two share.
 */
export function pairRows(keys: readonly string[], held: HeldBySection): Map<string, PairRole> {
  const roles = new Map<string, PairRole>()
  let first: string | null = null
  let passed: string[] = []
  for (const key of keys) {
    const { count = null, only } = held[key] ?? {}
    if (count === 0) {
      passed.push(key)
      continue
    }
    if (first !== null && count !== null && only !== 'first') {
      roles.set(first, 'first')
      for (const between of passed) roles.set(between, 'between')
      roles.set(key, 'second')
      first = null
    } else {
      first = count !== null && count <= SHORT_RAIL && only !== 'second' ? key : null
    }
    passed = []
  }
  return roles
}

/** Under this width every rail keeps a row of its own. */
export const useRoomForPairs = () => useMediaQuery('(min-width: 62em)', false, { getInitialValueInEffect: false })

/** What the sections hold as the page is left, own rails that loaded meanwhile among them. */
export const readAgain = (held: HeldBySection | undefined): HeldBySection | undefined =>
  held && Object.fromEntries(Object.entries(held).map(([key, h]) => [key, h?.again ? h.again() : h]))

/**
 * The rows of a page's sections, settled once per visit: from what each held when the page was
 * `ready`, not from what arrives later, so nothing on the screen changes its row. Only a pair one of
 * whose sides has emptied comes apart.
 */
export function useRailPairs(keys: readonly string[], held: HeldBySection | undefined): (key: string) => PairRole | undefined {
  const room = useRoomForPairs()
  const [settled, setSettled] = useState<HeldBySection | undefined>(held)
  if (!settled && held) setSettled(held)

  // A kept page comes back without mounting again: its effects run anew, and that is a new visit.
  const latest = useRef(held)
  useLayoutEffect(() => {
    latest.current = held
  })
  useLayoutEffect(() => () => setSettled(readAgain(latest.current)), [])

  if (!settled || !room) return () => undefined
  const roles = pairRows(keys, settled)
  const partner = new Map<string, string>()
  let first: string | null = null
  for (const [key, role] of roles) {
    if (role === 'first') first = key
    else if (role === 'second' && first) {
      partner.set(first, key)
      partner.set(key, first)
    }
  }
  const gone = (key: string | undefined) => key !== undefined && held?.[key]?.count === 0
  return (key) => {
    const role = roles.get(key)
    return role && role !== 'between' && (gone(key) || gone(partner.get(key))) ? undefined : role
  }
}

/** Set around the first of two rails that share a row, which then draws its titles as wide cards. */
export const SharedRow = createContext(false)

/** Whether a rail with `count` titles is to draw them as wide cards. */
export function useWideCards(count: number | undefined): boolean {
  const shared = useContext(SharedRow)
  return shared && count !== undefined && count > 0 && count <= SHORT_RAIL
}
