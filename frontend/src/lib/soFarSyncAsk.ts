import { useSyncExternalStore } from 'react'

export interface SoFarSyncAsk { trackers: { service: string; label: string }[]; seriesId: number }
let current: SoFarSyncAsk | null = null
let waivedThisLoad = false
const listeners = new Set<() => void>()
const emit = () => listeners.forEach((listener) => listener())

export function askSoFarSync(ask: SoFarSyncAsk) {
  if (current || waivedThisLoad || ask.trackers.length === 0) return
  current = ask
  emit()
}

export function closeSoFarSyncAsk(answered: boolean) {
  if (!answered) waivedThisLoad = true
  current = null
  emit()
}

export function resetSoFarSyncAsk() { current = null; waivedThisLoad = false; emit() }

export function useSoFarSyncAsk(): SoFarSyncAsk | null {
  return useSyncExternalStore(
    (listener) => { listeners.add(listener); return () => listeners.delete(listener) },
    () => current,
  )
}
