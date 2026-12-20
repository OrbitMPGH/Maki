import { useCallback, useEffect, useState, type Dispatch, type SetStateAction } from 'react'
import { postToWorker } from './pwa/serviceWorker'
import { syncPushSubscription } from '@/api/push'
import { clearQueueUser } from '@/pwa/progressQueue'
import { loadOfflineChapters } from '@/pwa/offlineChapters'

const PREFIX = 'maki-page:'
const TAB_SENTINEL = `${PREFIX}__tab__`
export const SCROLL_PREFIX = 'maki-scroll:'
let tabToken = 0
const visitedKeys = new Set<string>()

function syncVisitedWithStorage(): boolean {
  try {
    const stored = sessionStorage.getItem(TAB_SENTINEL)
    if (stored === null || stored !== String(tabToken)) { visitedKeys.clear(); return false }
    return true
  } catch { return true }
}

function markKeyVisited(key: string): void {
  if (!syncVisitedWithStorage()) {
    tabToken += 1
    try { sessionStorage.setItem(TAB_SENTINEL, String(tabToken)) } catch { /* storage unavailable; fall back to in-memory set */ }
  }
  visitedKeys.add(key)
}

export function clearTabState(): void {
  visitedKeys.clear()
  try {
    for (const key of Object.keys(sessionStorage)) { if (key.startsWith(PREFIX) || key.startsWith(SCROLL_PREFIX)) sessionStorage.removeItem(key) }
  } catch { /* storage unavailable; there is nothing remembered to leak */ }
  for (const listener of clearListeners) listener()
}

export function hasPageState(key: string): boolean {
  if (syncVisitedWithStorage() && visitedKeys.has(key)) return true
  try { return sessionStorage.getItem(PREFIX + key) !== null } catch { return false }
}
const clearListeners = new Set<() => void>()

export function onTabStateCleared(listener: () => void): () => void { clearListeners.add(listener); return () => { clearListeners.delete(listener) } }
const USER_KEY = 'maki-user'

export function noteSignedInUser(id: number): void {
  void postToWorker({ type: 'user', userId: id })
  void syncPushSubscription(id)
  try {
    const previous = sessionStorage.getItem(USER_KEY)
    if (previous !== null && previous !== String(id)) clearTabState()
    sessionStorage.setItem(USER_KEY, String(id))
    localStorage.setItem('maki-signed-in', '1')
  } catch { /* storage unavailable; nothing is remembered between users either */ }
}

export function noteSignedOut(): void {
  void postToWorker({ type: 'user', userId: null })
  clearQueueUser()
  void loadOfflineChapters(null)
  try { sessionStorage.removeItem(USER_KEY); localStorage.setItem('maki-signed-in', '0'); localStorage.removeItem('maki-start-route') } catch { /* see noteSignedInUser */ }
  clearTabState()
}

export function usePageState<T>(
  key: string | null,
  initial: T | (() => T),
): [T, Dispatch<SetStateAction<T>>] {
  const load = (k: string | null): { value: T; stored: boolean } => {
    try {
      const raw = k == null ? null : sessionStorage.getItem(PREFIX + k)
      if (raw) return { value: (JSON.parse(raw) as { v: T }).v, stored: true }
    } catch { /* unparseable or unavailable; the default is a fine answer */ }
    return { value: typeof initial === 'function' ? (initial as () => T)() : initial, stored: false }
  }
  const [slot, setSlot] = useState<{ key: string | null; value: T; dirty: boolean }>(() => { const loaded = load(key); return { key, value: loaded.value, dirty: false } })
  let current = slot
  if (slot.key !== key) { current = key != null && slot.key != null ? { key, value: load(key).value, dirty: false } : { key, value: slot.value, dirty: slot.dirty }; setSlot(current) }
  const setValue = useCallback<Dispatch<SetStateAction<T>>>((action) => {
    setSlot((prev) => {
      const next = typeof action === 'function' ? (action as (p: T) => T)(prev.value) : action
      if (Object.is(next, prev.value)) return prev
      return { key: prev.key, value: next, dirty: true }
    })
  }, [])
  useEffect(() => {
    if (current.key == null) return
    markKeyVisited(current.key)
    if (!current.dirty) return
    try { sessionStorage.setItem(PREFIX + current.key, JSON.stringify({ v: current.value })) } catch { /* private mode or a full quota; losing the snapshot beats failing the render */ }
  }, [current.key, current.value, current.dirty])
  return [current.value, setValue]
}

export function usePageStateMap<T extends object>(
  prefix: string,
  keys: { [K in keyof T]: string },
  defaults: T,
): [T, { [K in keyof T]: Dispatch<SetStateAction<T[K]>> }, (patch: Partial<T>) => void] {
  const loadAll = (p: string): T => {
    const out = { ...defaults }
    for (const k of Object.keys(keys) as (keyof T)[]) {
      try {
        const raw = sessionStorage.getItem(`${PREFIX}${p}:${keys[k]}`)
        if (raw) out[k] = (JSON.parse(raw) as { v: T[typeof k] }).v
      } catch { /* fallback to default */ }
    }
    return out
  }
  const [slot, setSlot] = useState<{ prefix: string; values: T; dirty: Set<keyof T> }>(() => ({ prefix, values: loadAll(prefix), dirty: new Set() }))
  let cur = slot
  if (slot.prefix !== prefix) { cur = { prefix, values: loadAll(prefix), dirty: new Set() }; setSlot(cur) }
  const patch = useCallback((next: Partial<T>) => {
    setSlot((prev) => {
      let changed = false
      const values = { ...prev.values }
      const dirty = new Set(prev.dirty)
      for (const k of Object.keys(next) as (keyof T)[]) {
        if (!Object.is(prev.values[k], next[k])) { values[k] = next[k] as T[typeof k]; dirty.add(k); changed = true }
      }
      return changed ? { ...prev, values, dirty } : prev
    })
  }, [])
  const [setters] = useState(() => {
    const map = {} as { [K in keyof T]: Dispatch<SetStateAction<T[K]>> }
    for (const k of Object.keys(keys) as (keyof T)[]) {
      map[k] = (action) => setSlot((prev) => {
        const v = typeof action === 'function' ? (action as (p: T[typeof k]) => T[typeof k])(prev.values[k]) : action
        if (Object.is(v, prev.values[k])) return prev
        const dirty = new Set(prev.dirty); dirty.add(k)
        return { ...prev, values: { ...prev.values, [k]: v }, dirty }
      })
    }
    return map
  })
  useEffect(() => {
    for (const k of Object.keys(keys) as (keyof T)[]) {
      const full = `${cur.prefix}:${keys[k]}`
      markKeyVisited(full)
      if (!cur.dirty.has(k)) continue
      try { sessionStorage.setItem(PREFIX + full, JSON.stringify({ v: cur.values[k] })) } catch { /* ignore */ }
    }
  }, [cur])
  return [cur.values, setters, patch]
}

export function useUnchangedSinceMount(deps: readonly unknown[]): boolean {
  const [atMount] = useState(deps)
  return deps.length === atMount.length && deps.every((d, i) => Object.is(d, atMount[i]))
}
