import { useReducer, useState, type Dispatch, type SetStateAction } from 'react'
import { t as now } from '@lingui/core/macro'
import { notifications } from '../../lib/toast'

export const savedToast = () => notifications.show({ message: now`Saved`, color: 'var(--ok)' })
export const okToast = (message: string, title?: string) => notifications.show({ ...(title ? { title } : {}), message, color: 'var(--ok)' })
export const errToast = (message: string, title?: string) => notifications.show({ ...(title ? { title } : {}), message, color: 'var(--danger)' })

export function moveItem<T>(items: readonly T[], index: number, direction: -1 | 1): T[] {
  const target = index + direction
  if (target < 0 || target >= items.length) return [...items]
  const next = [...items]
  ;[next[index], next[target]] = [next[target], next[index]]
  return next
}

export function toggleIn<T>(items: readonly T[], value: T): T[] {
  return items.includes(value) ? items.filter((v) => v !== value) : [...items, value]
}

/** Reloads a card's slice only when its own slice changes on the server or Discard runs. */
export function useSliceSync<S>(slice: S | undefined, load: (slice: S) => void, discarded = 0) {
  const key = slice === undefined ? undefined : JSON.stringify(slice)
  const [synced, setSynced] = useState<{ key: string; discarded: number } | null>(null)
  if (key !== undefined && (synced?.key !== key || synced.discarded !== discarded)) {
    setSynced({ key, discarded })
    load(JSON.parse(key) as S)
  }
}

export interface SettingsFormHandle<T> {
  form: T
  set: <K extends keyof T>(key: K, value: T[K]) => void
  patch: (changes: Partial<T>) => void
  setForm: Dispatch<SetStateAction<T>>
  dirty: boolean
  discard: () => void
}

/** Slice-backed settings form with render-time hydration, dirty tracking and Discard. */
export function useSettingsForm<T extends object>(
  slice: T | undefined,
  defaults: T,
  options?: { isDirty?: (draft: T, saved: T) => boolean },
): SettingsFormHandle<T> {
  const [form, setForm] = useState<T>(defaults)
  const [discarded, discard] = useReducer((n: number) => n + 1, 0)
  const key = slice === undefined ? undefined : JSON.stringify(slice)
  const [synced, setSynced] = useState<{ key: string; discarded: number } | null>(null)
  if (key !== undefined && (synced?.key !== key || synced.discarded !== discarded)) {
    setSynced({ key, discarded })
    setForm(JSON.parse(key) as T)
  }
  const set = <K extends keyof T>(field: K, value: T[K]) => setForm((f) => ({ ...f, [field]: value }))
  const patch = (changes: Partial<T>) => setForm((f) => ({ ...f, ...changes }))
  const dirty = slice !== undefined && (options?.isDirty ? options.isDirty(form, slice) : JSON.stringify(form) !== key)
  return { form, set, patch, setForm, dirty, discard }
}

export interface RecordFormHandle<T> {
  form: T | null
  draft: T | null
  set: <K extends keyof T>(key: K, value: T[K]) => void
  patch: (changes: Partial<T>) => void
  setForm: Dispatch<SetStateAction<T | null>>
  dirty: boolean
  discard: () => void
}

/** Whole-record settings form: reads live server data until edited, then tracks dirty against it. */
export function useRecordForm<T extends object>(
  data: T | undefined,
  options?: { keyOf?: (v: T) => string; isDirty?: (draft: T, saved: T) => boolean },
): RecordFormHandle<T> {
  const [draft, setDraft] = useState<T | null>(null)
  const form = draft ?? data ?? null
  const patch = (changes: Partial<T>) => setDraft((prev) => {
    const base = prev ?? data
    return base ? { ...base, ...changes } : prev
  })
  const set = <K extends keyof T>(field: K, value: T[K]) => patch({ [field]: value } as unknown as Partial<T>)
  const keyOf = options?.keyOf ?? JSON.stringify
  const dirty = draft !== null && data !== undefined && (options?.isDirty ? options.isDirty(draft, data) : keyOf(draft) !== keyOf(data))
  const discard = () => setDraft(null)
  return { form, draft, set, patch, setForm: setDraft, dirty, discard }
}
