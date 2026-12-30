import { useEffect, useSyncExternalStore } from 'react'
import type { Icon } from '../../lib/icons'

/** What an action did, for the toast that says so. */
export interface ActionDone {
  /** One line without a full stop. */
  did: string
  /** What it was done to. */
  name?: string
  cover?: string | null
  /** Puts it back. May return a promise that rejects, which the toast then says. */
  undo?: () => unknown
}

/** A second step inside the search window: a list to choose from. */
export type PaletteStep = { kind: 'rate'; seriesId: number } | { kind: 'background' }

/** Something the search window does when it is chosen. */
export interface PaletteAction {
  id: string
  /** What finds it besides its title, in the app's language and in English. */
  words: readonly string[]
  title: string
  /** How things stand, under the title. */
  state?: string
  icon: Icon
  /** Left out of the list when false. The server checks again. */
  allowed: boolean
  /** Ways of doing it, as buttons in the row. The first one is Enter's. */
  choices?: readonly { id: string; label: string }[]
  /** Opens a second step, which does the work in place of `run`. */
  step?: PaletteStep
  /** Rejects when it didn't work: the window then stays open and says why. */
  run?: (choice?: string) => Promise<ActionDone | void>
}

const lists = new Map<symbol, readonly PaletteAction[]>()
const listeners = new Set<() => void>()
let current: readonly PaletteAction[] = []

function changed() {
  current = [...lists.values()].flat()
  for (const listener of listeners) listener()
}

/** Offers a page's own actions in the search window for as long as the page is open. Pass a memoised list. */
export function usePaletteActions(list: readonly PaletteAction[]): void {
  useEffect(() => {
    if (list.length === 0) return
    const key = Symbol('palette actions')
    lists.set(key, list)
    changed()
    return () => {
      lists.delete(key)
      changed()
    }
  }, [list])
}

function subscribe(listener: () => void) {
  listeners.add(listener)
  return () => {
    listeners.delete(listener)
  }
}

export const usePageActions = () => useSyncExternalStore(subscribe, () => current)
