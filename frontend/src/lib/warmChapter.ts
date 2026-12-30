import { useEffect, useRef, useState, type FocusEvent, type PointerEvent } from 'react'
import { api } from '../api/client'
import { pageUrl, pageUrlNow, type ReaderManifest } from '../api/reader'
import { creditWindow } from '../pages/reader/creditWindow'
import { holdPage, pinPage } from '../pages/reader/pageBlobs'
import { getConnectivity } from './connectivity'
import { skipSpeculativeFetch } from './routePreload'
import { WARM_DELAY_MS, WARM_TOUCH_MS } from './warmRead'

/** How long pages are kept for a reader that never opens. */
export const WARM_KEEP_MS = 30_000
const MAX_CHAPTERS = 3
/** Chapters loading at the same time, so a mouse crossing a page of them takes nothing from what the page loads. */
const MAX_LOADING = 2

export interface WarmOptions {
  /** The page the link opens at, counted from 0 (`?page=` counts from 1). Without it, the saved place. */
  page?: number
  /** How many pages from there. Without it, one, or two where the series is read in pairs. */
  pages?: number
  /** It opens at its end, as turning back into the chapter before does. */
  toEnd?: boolean
}

export type PageList = Pick<ReaderManifest, 'pageCount' | 'pageVersion' | 'resumePage' | 'prefs' | 'credits'>

interface Warm {
  /** The page list, asked for once and never handed to the reader: its saved place is only good for guessing. */
  list: Promise<PageList | null>
  pins: Map<string, () => void>
  timer: ReturnType<typeof setTimeout> | undefined
}

// Oldest first.
const warm = new Map<number, Warm>()

function forget(chapterId: number) {
  const entry = warm.get(chapterId)
  if (!entry) return
  warm.delete(chapterId)
  clearTimeout(entry.timer)
  for (const release of entry.pins.values()) release()
}

function keep(chapterId: number): Warm {
  const known = warm.get(chapterId)
  const entry: Warm = known ?? {
    // A chapter without a file, or one you may not see, answers with an error: then there is nothing to load.
    list: api<PageList>(`/reader/chapter/${chapterId}`).catch(() => null),
    pins: new Map(),
    timer: undefined,
  }
  clearTimeout(entry.timer)
  entry.timer = setTimeout(() => forget(chapterId), WARM_KEEP_MS)
  warm.delete(chapterId)
  warm.set(chapterId, entry)
  for (const oldest of warm.keys()) {
    if (warm.size <= MAX_CHAPTERS) break
    forget(oldest)
  }
  return entry
}

/** The page a chapter opens at: the one asked for, or its saved place. */
export function openingPage(list: PageList, asked?: number): number {
  const last = Math.max(0, list.pageCount - 1)
  if (asked !== undefined) return Math.min(asked, last)
  const saved = list.resumePage <= last ? Math.max(0, list.resumePage) : 0
  // Credit pages left out at the start are not what the reader opens on.
  const hidden = list.prefs.hideCredits && list.credits ? list.credits.headPages : 0
  return Math.min(last, Math.max(saved, hidden))
}

// The last one asked for goes first: that is where the pointer is now.
const queue: (() => Promise<void>)[] = []
let slots = { taken: 0 }

function load(job: () => Promise<void>) {
  if (slots.taken >= MAX_LOADING) {
    queue.push(job)
    return
  }
  const mine = slots
  mine.taken++
  void job()
    .catch(() => {})
    .then(() => {
      mine.taken--
      if (mine !== slots) return
      const next = queue.pop()
      if (next) load(next)
    })
}

/**
 * Loads the pages a chapter opens on before the reader does, and keeps them until a reader has taken
 * them or 30 seconds have passed. Two chapters load at a time, and three at most are kept: the oldest
 * goes first. The reader still asks for its own page list and resumes from that one, so nothing here can
 * move your place. Does nothing offline or while the browser saves data. The returned function stops
 * what has not started yet.
 */
export function warmChapter(chapterId: number, { page, pages, toEnd = false }: WarmOptions = {}): () => void {
  if (skipSpeculativeFetch() || getConnectivity() === 'offline') return () => {}
  let cancelled = false
  load(async () => {
    if (cancelled) return
    const entry = keep(chapterId)
    const list = await entry.list
    if (!list || list.pageCount <= 0) return
    const count = pages ?? (toEnd || list.prefs.mode === 'double' ? 2 : 1)
    const credits = list.credits ? { ...list.credits, pageVersion: list.pageVersion } : undefined
    const shown = creditWindow(list.pageCount, credits, true, list.prefs.hideCredits)
    const from = toEnd ? Math.max(0, shown.last + 1 - count) : openingPage(list, page)
    const arriving: Promise<unknown>[] = []
    for (let i = from; i < Math.min(from + count, list.pageCount); i++) {
      const src = pageUrlNow(chapterId, i, false, list.pageVersion) ?? (await pageUrl(chapterId, i, false, list.pageVersion))
      if (cancelled || warm.get(chapterId) !== entry) break
      // Pinned anew each time: a reader that came and went took the page with it.
      const before = entry.pins.get(src)
      entry.pins.set(src, pinPage(src))
      before?.()
      arriving.push(holdPage(src))
    }
    await Promise.allSettled(arriving)
  })
  return () => {
    cancelled = true
  }
}

/** Forgets every warm-up, for tests. */
export function resetWarmChapters() {
  queue.length = 0
  slots = { taken: 0 }
  for (const chapterId of [...warm.keys()]) forget(chapterId)
}

export interface WarmHandlers {
  onPointerEnter: (event: PointerEvent) => void
  onPointerLeave: (event: PointerEvent) => void
  onPointerDown: (event: PointerEvent) => void
  onPointerCancel: (event: PointerEvent) => void
  onFocus: (event: FocusEvent) => void
  onBlur: (event: FocusEvent) => void
}

/**
 * Handlers for a link or button that opens a chapter: its first pages start loading once the mouse or
 * the keyboard focus has rested on it for 80 ms, or when a finger lands. Leaving, or a touch that turns
 * into a scroll, stops what has not started. The same object on every draw, with no observer and no
 * query behind it, so a page may have sixty. Pass null while the chapter is not known.
 *
 * Links to `/read/` and buttons marked `data-read` have this already (`warmReadOnIntent`).
 */
export function useWarmRead(chapterId: number | null | undefined, options: WarmOptions = {}): WarmHandlers {
  const latest = useRef({ chapterId, options })
  useEffect(() => {
    latest.current = { chapterId, options }
  })
  const [warmer] = useState(() => {
    let timer: ReturnType<typeof setTimeout> | undefined
    let cancel: (() => void) | undefined
    const start = () => {
      timer = undefined
      const { chapterId: id, options: at } = latest.current
      if (id != null) cancel = warmChapter(id, at)
    }
    const wait = (delay = WARM_DELAY_MS) => {
      clearTimeout(timer)
      timer = setTimeout(start, delay)
    }
    const stop = () => {
      clearTimeout(timer)
      timer = undefined
      cancel?.()
      cancel = undefined
    }
    const handlers: WarmHandlers = {
      onPointerEnter: (event) => {
        if (event.pointerType !== 'touch') wait()
      },
      // A finger that lifts leaves too, right before the click that opens the reader.
      onPointerLeave: (event) => {
        if (event.pointerType !== 'touch') stop()
        else if (timer !== undefined) {
          clearTimeout(timer)
          start()
        }
      },
      onPointerDown: (event) => {
        if (event.pointerType === 'touch') wait(WARM_TOUCH_MS)
      },
      onPointerCancel: stop,
      onFocus: (event) => {
        if (event.target.matches(':focus-visible')) wait()
      },
      onBlur: stop,
    }
    // A button that goes away because it was pressed must not stop its own warm-up, only a wait.
    return { handlers, unmount: () => clearTimeout(timer) }
  })
  useEffect(() => warmer.unmount, [warmer])
  return warmer.handlers
}
