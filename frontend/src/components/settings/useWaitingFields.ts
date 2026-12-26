import { useState } from 'react'

/** What still waits once `sent` is stored: a field typed on since then keeps its new value. */
export function stillWaiting<T extends object>(draft: T, sent: T): T {
  const next = { ...draft }
  for (const key of Object.keys(sent) as (keyof T)[]) if (next[key] === sent[key]) delete next[key]
  return next
}

/**
 * The typed fields of a card whose other controls save at once. What is typed is kept apart from the
 * stored record, so a switch saving beside it neither sends it nor wipes it, and only a field that
 * differs from the stored one waits for Save. `names` are the fields' labels, for the heading.
 */
export function useWaitingFields<T extends object>(
  /** As stored, or undefined while it loads. */
  stored: T | undefined,
  /** Shown until the stored values are in. */
  fallback: T,
  names: Record<keyof T, string>,
) {
  const [draft, setDraft] = useState<Partial<T>>({})
  const changed = stored
    ? (Object.keys(names) as (keyof T)[]).filter((key) => draft[key] !== undefined && draft[key] !== stored[key])
    : []

  return {
    values: { ...(stored ?? fallback), ...draft } as T,
    changes: Object.fromEntries(changed.map((key) => [key, draft[key]])) as Partial<T>,
    unsaved: changed.map((key) => names[key]),
    set: (patch: Partial<T>) => setDraft((current) => ({ ...current, ...patch })),
    /** These went through. */
    saved: (sent: Partial<T>) => setDraft((current) => stillWaiting(current, sent)),
    discard: () => setDraft({}),
  }
}
