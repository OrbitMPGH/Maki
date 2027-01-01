import { useSyncExternalStore } from 'react'

/**
 * A sitting is the list "Catch up" on Home was started with: the chapters of several series that the
 * reader goes through in one go. It is kept on this device for each account, for a day after it was
 * last used. In incognito nothing of it is saved.
 */

const DAY_MS = 86_400_000
const keyOf = (userId: number) => `maki-sitting:${userId}`

export interface SittingChapter {
  id: number
  /** As the server wrote it; `serverChapterLabel` turns it into the house form. */
  label: string
  number: number | null
  /** The last number of a file whose chapters are read as one. */
  end: number | null
  /** Where it was left, counted from 0. */
  page: number
  pageCount: number
  /** How long the whole chapter takes at the reader's pace. Null when that is unknown. */
  seconds: number | null
}

export interface SittingSeries {
  id: number
  title: string
  coverUrl: string | null
  chapters: SittingChapter[]
}

export interface Sitting {
  startedAt: number
  usedAt: number
  /** In the order they are read. */
  series: SittingSeries[]
  /** Finished in this sitting. */
  done: number[]
  /** The chapter of it opened last. */
  current: number | null
  /** Time spent reading in it, from the reader's clock. */
  seconds: number
  /** Everything there was to catch up on is in it, so its end can say "You're caught up". */
  whole: boolean
}

export interface SittingState {
  sitting: Sitting | null
  /** Series passed over on the end screen. They leave the sitting once a chapter of another one opens. */
  passed: readonly number[]
}

const NOTHING: SittingState = { sitting: null, passed: [] }

let userId: number | null = null
let state: SittingState = NOTHING
let saving = true
const listeners = new Set<() => void>()

const isNumber = (value: unknown): value is number => typeof value === 'number' && Number.isFinite(value)

const isFresh = (sitting: Sitting) => Math.abs(Date.now() - sitting.usedAt) < DAY_MS

/** What an older or a damaged copy holds is dropped rather than repaired: the list is quickly made again. */
function read(id: number): Sitting | null {
  try {
    const found = JSON.parse(localStorage.getItem(keyOf(id)) ?? 'null') as Sitting | null
    if (!found || !isNumber(found.usedAt) || !isNumber(found.startedAt) || !isNumber(found.seconds)) return null
    if (!Array.isArray(found.series) || !Array.isArray(found.done)) return null
    if (!found.series.every((s) => isNumber(s?.id) && Array.isArray(s.chapters) && s.chapters.every((c) => isNumber(c?.id)))) return null
    return isFresh(found) ? found : null
  } catch {
    return null
  }
}

function write(sitting: Sitting | null) {
  if (userId === null || !saving) return
  try {
    if (sitting) localStorage.setItem(keyOf(userId), JSON.stringify(sitting))
    else localStorage.removeItem(keyOf(userId))
  } catch {
    // A full or blocked storage: the sitting lasts as long as this tab.
  }
}

function set(next: Partial<SittingState>) {
  const before = state
  state = { ...state, ...next }
  if (state.sitting !== before.sitting) write(state.sitting)
  for (const listener of listeners) listener()
}

/** Whose sitting this is. Reads the one kept for that account, and changes nothing for the same one. */
export function bindSitting(id: number | null): void {
  if (id === userId) return
  userId = id
  state = { sitting: id === null ? null : read(id), passed: [] }
}

export function getSitting(): SittingState {
  return state
}

function subscribe(listener: () => void) {
  listeners.add(listener)
  return () => {
    listeners.delete(listener)
  }
}

export function useSitting(): SittingState {
  return useSyncExternalStore(subscribe, getSitting, getSitting)
}

if (typeof window !== 'undefined') {
  // Another tab of the same account started one, or went on in it.
  window.addEventListener('storage', (event) => {
    if (userId === null || !saving || event.key !== keyOf(userId)) return
    state = { ...state, sitting: read(userId) }
    for (const listener of listeners) listener()
  })
}

export function startSitting(series: SittingSeries[], whole: boolean): void {
  const now = Date.now()
  set({ sitting: { startedAt: now, usedAt: now, series, done: [], current: null, seconds: 0, whole }, passed: [] })
}

export function endSitting(): void {
  set({ sitting: null, passed: [] })
}

/** For an app that stays open for days: the kept one is only looked at when an account is bound. */
export function endOldSitting(): void {
  if (state.sitting && !isFresh(state.sitting)) endSitting()
}

/**
 * Off while reading incognito. What the sitting gains then is gone when it is switched on again: those
 * chapters are not on record either.
 */
export function keepSitting(on: boolean): void {
  if (on === saving) return
  saving = on
  if (on && userId !== null) set({ sitting: read(userId), passed: [] })
}

const isLeft = (sitting: Sitting, chapterId: number) => !sitting.done.includes(chapterId)

/** Whether the chapter belongs to the sitting: one still to be read, or the one opened last. */
export function inSitting(sitting: Sitting | null, chapterId: number): boolean {
  if (!sitting || !sitting.series.some((s) => s.chapters.some((c) => c.id === chapterId))) return false
  return sitting.current === chapterId || isLeft(sitting, chapterId)
}

/** What is still to be read, series by series, in order. */
export function leftIn(sitting: Sitting | null, passed: readonly number[] = []): SittingSeries[] {
  if (!sitting) return []
  return sitting.series
    .filter((s) => !passed.includes(s.id))
    .map((s) => ({ ...s, chapters: s.chapters.filter((c) => isLeft(sitting, c.id)) }))
    .filter((s) => s.chapters.length > 0)
}

export const countLeft = (sitting: Sitting | null) => leftIn(sitting).reduce((sum, s) => sum + s.chapters.length, 0)

export interface SittingStop {
  series: SittingSeries
  chapter: SittingChapter
}

/**
 * The chapter after `chapterId`: the next one further down the list, or the first one left when it was
 * the last. A chapter that isn't `usable` can't be opened now: it ends its series' part, as a missing
 * number does, so that nothing is passed over without a word.
 */
export function nextInSitting(
  { sitting, passed }: SittingState,
  chapterId: number,
  usable: (chapterId: number) => boolean = () => true,
): SittingStop | null {
  if (!sitting) return null
  let here = false
  let first: SittingStop | null = null
  for (const series of sitting.series) {
    let before = series.chapters.some((c) => c.id === chapterId)
    for (const chapter of series.chapters) {
      if (chapter.id === chapterId) {
        here = true
        before = false
        continue
      }
      if (!isLeft(sitting, chapter.id) || passed.includes(series.id)) continue
      if (!usable(chapter.id)) {
        // One before the chapter on screen has been passed already.
        if (before) continue
        break
      }
      if (here) return { series, chapter }
      first ??= { series, chapter }
    }
  }
  return first
}

/** What is left of a chapter from the page it was left at, at the reader's pace. */
export function secondsLeftOf(chapter: SittingChapter): number | null {
  if (chapter.seconds === null) return null
  return chapter.pageCount > 0 ? chapter.seconds * Math.min(1, Math.max(0, 1 - chapter.page / chapter.pageCount)) : chapter.seconds
}

/** Null when one of them has no pace: a time that leaves something out would be wrong. */
export function secondsOf(chapters: SittingChapter[]): number | null {
  let sum = 0
  for (const chapter of chapters) {
    const seconds = secondsLeftOf(chapter)
    if (seconds === null) return null
    sum += seconds
  }
  return sum
}

/** A chapter opened in the reader. One of the sitting takes over as its present one; any other leaves the list as it is. */
export function enterChapter(chapterId: number): void {
  const { sitting, passed } = state
  if (!sitting || !inSitting(sitting, chapterId)) {
    if (passed.length > 0) set({ passed: [] })
    return
  }
  if (sitting.current === chapterId && passed.length === 0) return
  const series = sitting.series
    .map((s) =>
      passed.includes(s.id) && !s.chapters.some((c) => c.id === chapterId)
        ? { ...s, chapters: s.chapters.filter((c) => !isLeft(sitting, c.id)) }
        : s,
    )
    .filter((s) => s.chapters.length > 0)
  set({ sitting: { ...sitting, usedAt: Date.now(), current: chapterId, series, whole: sitting.whole && passed.length === 0 }, passed: [] })
}

export function finishChapter(chapterId: number): void {
  const { sitting } = state
  if (!sitting || !inSitting(sitting, chapterId) || !isLeft(sitting, chapterId)) return
  set({ sitting: { ...sitting, usedAt: Date.now(), done: [...sitting.done, chapterId] } })
}

export function addReadingTime(seconds: number): void {
  const { sitting } = state
  if (sitting && seconds > 0) set({ sitting: { ...sitting, usedAt: Date.now(), seconds: sitting.seconds + seconds } })
}

export function passSeries(seriesId: number): void {
  if (!state.passed.includes(seriesId)) set({ passed: [...state.passed, seriesId] })
}

/** Takes back the last series passed over, or with `all` every one. */
export function unpassSeries(all = false): void {
  if (state.passed.length > 0) set({ passed: all ? [] : state.passed.slice(0, -1) })
}

export interface SittingAnswer {
  left: { chapterId: number; page: number; pageCount: number }[]
  read: number[]
}

/** The chapters to ask the server about: all that are left, but not the one open in the reader. */
export const askedOf = (sitting: Sitting, open: number | null = null) =>
  sitting.series.flatMap((s) => s.chapters.filter((c) => isLeft(sitting, c.id) && c.id !== open).map((c) => c.id))

/**
 * Takes in what the server says about the chapters in `asked`. One read elsewhere drops out. One that is
 * gone ends its series' part, as a missing number does; with unread ones after it, the end no longer
 * says that nothing is left.
 */
export function reconcileSitting(asked: number[], { left, read: readSince }: SittingAnswer): void {
  const { sitting } = state
  if (!sitting) return
  const pages = new Map(left.map((c) => [c.chapterId, c]))
  let changed = false
  let { whole } = sitting
  const series = sitting.series
    .map((s) => {
      const chapters: SittingChapter[] = []
      let ended = false
      for (const chapter of s.chapters) {
        const at = pages.get(chapter.id)
        if (!isLeft(sitting, chapter.id) || !asked.includes(chapter.id)) {
          chapters.push(chapter)
        } else if (at) {
          if (ended) whole = false
          else chapters.push(at.page === chapter.page && at.pageCount === chapter.pageCount ? chapter : { ...chapter, page: at.page, pageCount: at.pageCount })
        } else if (!readSince.includes(chapter.id)) {
          ended = true
        }
      }
      if (chapters.length === s.chapters.length && chapters.every((c, i) => c === s.chapters[i])) return s
      changed = true
      return { ...s, chapters }
    })
    .filter((s) => s.chapters.length > 0)
  if (changed) set({ sitting: { ...sitting, series, whole } })
}

/** A chapter that turned out to be unreadable: like one that is gone, it ends its series' part. */
export function dropUnreadable(chapterId: number): void {
  const { sitting } = state
  if (!sitting || !inSitting(sitting, chapterId)) return
  const series = sitting.series
    .map((s) => {
      const from = s.chapters.findIndex((c) => c.id === chapterId)
      return from < 0 ? s : { ...s, chapters: s.chapters.filter((c, i) => i < from || (c.id !== chapterId && !isLeft(sitting, c.id))) }
    })
    .filter((s) => s.chapters.length > 0)
  set({ sitting: { ...sitting, series, whole: false } })
}

/** Forgets everything, for tests and stories. */
export function resetSitting(sitting: Sitting | null = null): void {
  if (userId !== null) localStorage.removeItem(keyOf(userId))
  saving = true
  state = { sitting, passed: [] }
  for (const listener of listeners) listener()
}
