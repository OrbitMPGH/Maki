import { useLayoutEffect, useMemo, useState } from 'react'
import { onTabStateCleared } from './pageState'

/** The reading progress of one series as a page last showed it. */
export interface Shown {
  read: number
  readable: number
  nextChapterId: number | null
  /** The page of the next chapter it would open at. */
  page: number
}

export interface Return {
  /** What was shown before the reader opened. Compare it with the new data once that has landed. */
  from: Shown
  /** Call it when the movement has started, or when nothing changed. From then on it is null again. */
  done: () => void
}

const STORAGE_KEY = 'maki-shown'
const MAX_SERIES = 50

/** Home shows other figures of a series than its page does, and at another time, so it is remembered apart. */
const keyOf = (seriesId: number, home: boolean) => (home ? -seriesId : seriesId)

const isReader = (path: string) => path.startsWith('/read/')

function load(): Map<number, Shown> {
  try {
    return new Map(JSON.parse(sessionStorage.getItem(STORAGE_KEY) ?? '[]') as [number, Shown][])
  } catch {
    return new Map()
  }
}

/** Newest last. In sessionStorage too, because iOS may reload the installed app while you read. */
let shown = load()
/** The series read since the reader opened. */
let reading = new Set<number>()
/** What the reader was just left with, until a page takes it or the app moves on. */
let returned = new Map<number, Shown>()
let expiry: ReturnType<typeof setTimeout> | undefined

function forgetReturn() {
  clearTimeout(expiry)
  expiry = undefined
  returned = new Map()
}

onTabStateCleared(() => {
  shown = new Map()
  reading = new Set()
  forgetReturn()
  try {
    sessionStorage.removeItem(STORAGE_KEY)
  } catch { /* storage unavailable; there is nothing stored either */ }
})

/** A page says what it shows of a series, once it rests: not while its data is on the way, nor mid-movement. */
export function rememberShown(seriesId: number, now: Shown, home = false): void {
  const key = keyOf(seriesId, home)
  const before = shown.get(key)
  shown.delete(key)
  shown.set(key, now)
  for (const id of shown.keys()) {
    if (shown.size <= MAX_SERIES) break
    shown.delete(id)
  }
  if (before && (Object.keys(now) as (keyof Shown)[]).every((key) => before[key] === now[key])) return
  try {
    sessionStorage.setItem(STORAGE_KEY, JSON.stringify([...shown]))
  } catch { /* storage unavailable; it still holds until a reload */ }
}

/** The reader says which series the open chapter belongs to. */
export function noteReading(seriesId: number): void {
  reading.add(seriesId)
}

/** Every change of address, before the new page renders (lib/pageTransition.ts). */
export function noteRoute(from: string, to: string): void {
  if (from === to) return
  if (isReader(to)) {
    if (!isReader(from)) reading = new Set()
    forgetReturn()
    return
  }
  // The start address only leads on to the start page.
  if (from === '/') return
  forgetReturn()
  if (!isReader(from)) return
  for (const id of reading) {
    for (const key of [id, keyOf(id, true)]) {
      const before = shown.get(key)
      if (before) returned.set(key, before)
    }
  }
  reading = new Set()
}

/** What `useReturn` answers a page that is about to draw, without taking it. */
export function peekReturn(seriesId: number | null | undefined, home = false): Shown | null {
  return (seriesId != null && returned.get(keyOf(seriesId, home))) || null
}

/**
 * Answers once when the reader was just left and it had a chapter of this series open: with what the app
 * showed of the series before. Null on a first visit, a reload, a link from anywhere else, and after a
 * mark by hand. A kept page (Home) gets its answer when it is shown again, before that is painted.
 */
export function useReturn(seriesId: number | null | undefined, home = false): Return | null {
  const [held, setHeld] = useState(() => ({ id: seriesId, from: peekReturn(seriesId, home) }))

  useLayoutEffect(() => {
    const from = peekReturn(seriesId, home)
    if (from) {
      setHeld((now) => (now.id === seriesId && now.from === from ? now : { id: seriesId, from }))
      // Everything that opens with the page may ask; a part that mounts later may not.
      expiry ??= setTimeout(forgetReturn, 0)
    }
    // Also when a kept page is put away, so it doesn't come back with an old answer.
    return () => setHeld((now) => (now.from ? { id: null, from: null } : now))
  }, [seriesId, home])

  const from = held.id === seriesId ? held.from : null
  return useMemo(
    () => from && { from, done: () => setHeld((now) => (now.from === from ? { id: null, from: null } : now)) },
    [from],
  )
}
