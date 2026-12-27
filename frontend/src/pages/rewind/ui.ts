import { useSyncExternalStore } from 'react'

/** What the buttons on the pages have changed. The words read it through React, the pictures directly. */
export interface UiState {
  genre: number
  time: number
  habit: number
  /** Index into the year's first dates, or -1 while none is picked. */
  date: number
  /** The series they said they read most, or -1. */
  guess: number
  seam: number
  flipped: boolean
  saved: 'idle' | 'busy' | 'done' | 'failed'
}

export class Ui {
  state: UiState
  /** How far each sticker on the card was moved, as shares of the card's width. */
  readonly moved: [number, number][] = []
  private readonly listeners = new Set<() => void>()

  constructor(start: UiState) {
    this.state = start
  }

  set(patch: Partial<UiState>): void {
    this.state = { ...this.state, ...patch }
    for (const listener of this.listeners) listener()
  }

  readonly subscribe = (listener: () => void) => {
    this.listeners.add(listener)
    return () => {
      this.listeners.delete(listener)
    }
  }
}

export function useUi<T>(ui: Ui, pick: (state: UiState) => T): T {
  return useSyncExternalStore(ui.subscribe, () => pick(ui.state))
}
