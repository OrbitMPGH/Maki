import { useSyncExternalStore } from 'react'

export type CardProgressMode = 'downloads' | 'reading'
let progress: CardProgressMode = 'downloads'
const listeners = new Set<() => void>()

export function setCardProgress(next: CardProgressMode) {
  if (next === progress) return
  progress = next
  listeners.forEach((l) => l())
}

function subscribe(listener: () => void) { listeners.add(listener); return () => listeners.delete(listener) }

export function useCardProgress(): CardProgressMode { return useSyncExternalStore(subscribe, () => progress, () => progress) }
