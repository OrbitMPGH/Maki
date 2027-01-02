import type { SourceMatchState } from '../api/hooks'
import type { RemovedShortlistEntry } from '../api/shortlist'
import type { QueueItemDto } from '../api/types'
import type { FollowedMark } from './followedAdds'

/**
 * Where an added series stands. It moves down this list and never back up, except out of an end
 * (`idle`, `noSource`, `failed`) when somebody does something about it.
 */
export type FollowStep =
  | 'added'
  | 'matching'
  | 'waiting'
  | 'downloading'
  /** In the library, and none of the chapters it has now downloads by itself. */
  | 'idle'
  | 'noSource'
  | 'failed'
  | 'ready'

/** A queue row, cut down to what is followed. */
export interface FollowRow {
  id: number
  /** Null for a release, which stands for more than one chapter. */
  chapterId: number | null
  number: string | null
  title: string | null
  release: boolean
  status: string
  pagesDone: number
  pagesTotal: number
}

/** The chapter that can be read. All null when nobody could tell which one it is. */
export interface ReadyChapter {
  id: number | null
  number: string | null
  title: string | null
}

export interface NewFollow {
  seriesId: number
  providerId: string
  title: string
  cover: string | null
  /** What the series downloads by itself, as the server saved it: All, None, MainOnly or Smart. */
  mode: string
  /** What the add took off the shortlist, for Undo. */
  shortlistEntry?: RemovedShortlistEntry | null
}

export interface FollowedAdd extends NewFollow {
  step: FollowStep
  /** Every source the match asks, and what it answered. */
  sources: Readonly<Record<string, SourceMatchState>>
  /** How many sources have it. Null until the match is over. */
  found: number | null
  /** Sources that could not be searched, so "none has it" would claim too much. */
  unsearched: number
  rows: ReadonlyMap<number, FollowRow>
  /** The row a download step is about. */
  current: FollowRow | null
  /** Chapters on disk, while one that comes before them still downloads. */
  landed: readonly ReadyChapter[]
  /** What Read opens. */
  chapter: ReadyChapter | null
  /** An Undo that runs, or why the last one failed. */
  undo: 'running' | { reason: string } | null
  /** The ready chapter was opened, or its toast went. */
  over: boolean
}

const RUNNING = new Set(['FetchingPages', 'Downloading', 'Validating', 'Packaging', 'Importing'])
const HELD = new Set(['Queued', 'Resolving', 'RateLimited', 'Waiting', 'AwaitingImport'])

export const followRow = (item: QueueItemDto): FollowRow => ({
  id: item.id,
  chapterId: item.chapterId || null,
  number: item.chapterNumber,
  title: item.chapterTitle,
  release: (item.protocol ?? 'scraper') !== 'scraper',
  status: item.status,
  pagesDone: item.pagesDone,
  pagesTotal: item.pagesTotal,
})

export const isRunning = (row: FollowRow) => RUNNING.has(row.status)

/** A chapter without a number counts as the first: a one-shot, or one nobody could name. */
const order = (chapter: { number: string | null }) => (chapter.number === null ? -Infinity : Number(chapter.number))

function first<T extends { number: string | null }>(list: readonly T[]): T | null {
  return list.reduce<T | null>((best, one) => (best && order(best) <= order(one) ? best : one), null)
}

/** The running row a reader would want first. A release has no number and stands behind the chapters. */
function runningRow(add: FollowedAdd): FollowRow | null {
  const running = [...add.rows.values()].filter(isRunning)
  return first(running.filter((row) => !row.release)) ?? running[0] ?? null
}

/** Ready once a chapter is there and none before it is still coming. */
function withLanded(add: FollowedAdd): FollowedAdd {
  if (add.step === 'ready' || add.landed.length === 0) return add
  // The row of a chapter says so a moment before the chapter does, and two can finish side by side.
  const done = [...add.rows.values()]
    .filter((row) => row.status === 'Completed' && !row.release && row.chapterId !== null)
    .map((row): ReadyChapter => ({ id: row.chapterId, number: row.number, title: row.title }))
  const chapter = first([...add.landed, ...done])
  if (!chapter) return add
  const before = [...add.rows.values()].some((row) => isRunning(row) && !row.release && order(row) < order(chapter))
  return before ? add : { ...add, step: 'ready', chapter }
}

/** How far the step's own bar is, 0 to 1, or null for a step without one. */
export function stepProgress(add: FollowedAdd): number | null {
  switch (add.step) {
    case 'matching': {
      const states = Object.values(add.sources)
      if (add.found !== null) return 1
      return states.length > 0 ? states.filter((state) => state !== 'Searching').length / states.length : 0
    }
    case 'downloading':
      return add.current && add.current.pagesTotal > 0 ? Math.min(1, add.current.pagesDone / add.current.pagesTotal) : 0
    case 'ready':
      return 1
    default:
      return null
  }
}

/** How far the whole way is, for the bar several adds share. An end counts as arrived. */
export function wayProgress(add: FollowedAdd): number {
  const step = stepProgress(add) ?? 0
  if (add.step === 'added') return 0
  if (add.step === 'matching') return 0.3 * step
  if (add.step === 'waiting') return 0.3
  return add.step === 'downloading' ? 0.3 + 0.7 * step : 1
}

export const isOnItsWay = (add: FollowedAdd) => ['added', 'matching', 'waiting', 'downloading'].includes(add.step)

/** The sources that have it so far, and how many are asked. */
export function sourceCount(add: FollowedAdd): { found: number; asked: number } {
  const states = Object.values(add.sources)
  // Another source's links can add one after its own search came up empty, so the end result counts.
  const found = add.found ?? states.filter((state) => state === 'Matched').length
  return { found, asked: Math.max(states.length, found) }
}

/**
 * The series added during this visit, from the press on Add until a chapter can be read. Only facts:
 * what they are fed from, the words and the toast are in `components/discover/followAdds.tsx`.
 */
export class FollowedAdds {
  private readonly adds = new Map<number, FollowedAdd>()
  /** Adds on their way to the server, by the ticket `begin` gave out. */
  private readonly adding = new Map<object, string>()
  /** What came in for a series nobody knows yet, which may be the one just being added. */
  private early: { seriesId: number; change: (add: FollowedAdd) => FollowedAdd }[] = []
  private readonly removed = new Set<number>()
  private readonly listeners = new Set<() => void>()
  private inToast: readonly FollowedAdd[] = []

  readonly subscribe = (listener: () => void): (() => void) => {
    this.listeners.add(listener)
    return () => {
      this.listeners.delete(listener)
    }
  }

  /** What the toast is about, oldest first. The same list until one of them changes. */
  readonly shown = (): readonly FollowedAdd[] => this.inToast

  get(seriesId: number): FollowedAdd | undefined {
    return this.adds.get(seriesId)
  }

  all(): FollowedAdd[] {
    return [...this.adds.values()]
  }

  /** Taken out of the library again during this visit. */
  wasRemoved(seriesId: number | null | undefined): boolean {
    return seriesId != null && this.removed.has(seriesId)
  }

  /** From the press. The ticket goes to `follow` or `drop`. */
  begin(providerId: string): object {
    const ticket = {}
    this.adding.set(ticket, providerId)
    this.emit()
    return ticket
  }

  drop(ticket: object): void {
    this.adding.delete(ticket)
    if (this.adding.size === 0) this.early = []
    this.emit()
  }

  /** Whether the ticket still counts. It doesn't once somebody else signed in. */
  expects(ticket: object): boolean {
    return this.adding.has(ticket)
  }

  /** The series is in the library. `quiet` follows it without a toast until a chapter is ready. */
  follow(ticket: object, series: NewFollow, quiet = false): void {
    if (!this.adding.delete(ticket)) return
    let add: FollowedAdd = {
      ...series,
      step: 'added',
      sources: {},
      found: null,
      unsearched: 0,
      rows: new Map(),
      current: null,
      landed: [],
      chapter: null,
      undo: null,
      over: false,
    }
    for (const { seriesId, change } of this.early) if (seriesId === series.seriesId) add = change(add)
    if (this.adding.size === 0) this.early = []
    this.adds.set(add.seriesId, add)
    if (!quiet || add.step === 'ready') this.inToast = [...this.inToast, add]
    this.emit()
  }

  source(seriesId: number, name: string, state: SourceMatchState): void {
    this.change(seriesId, (add) => {
      // Not delivered in order for certain, so a late "Searching" never takes an answer back.
      if (add.found !== null || (state === 'Searching' && add.sources[name])) return add
      return { ...add, step: add.step === 'added' ? 'matching' : add.step, sources: { ...add.sources, [name]: state } }
    })
  }

  matchFinished(seriesId: number, found: number, unsearched = 0): void {
    this.change(seriesId, (add) => {
      const open = add.step === 'added' || add.step === 'matching' || add.step === 'noSource'
      const step = !open ? add.step : found === 0 ? 'noSource' : add.mode === 'None' ? 'idle' : 'matching'
      return { ...add, found, unsearched, step }
    })
  }

  row(seriesId: number, row: FollowRow): void {
    this.change(seriesId, (add) => this.withRows(add, new Map(add.rows).set(row.id, row)))
  }

  /** The whole queue of the series as the server has it, asked for once nothing moves. */
  queue(seriesId: number, rows: readonly FollowRow[]): void {
    this.change(seriesId, (add) => {
      // A finished row is off the queue but still says which number its chapter has.
      const done = [...add.rows.values()].filter((row) => row.status === 'Completed')
      const next = this.withRows(add, new Map([...done, ...rows].map((row) => [row.id, row])))
      if (runningRow(next)) return next
      if (next.step === 'ready' || next.step === 'idle' || next.found === 0) return next
      if (rows.some((row) => HELD.has(row.status))) return next.step === 'downloading' ? next : { ...next, step: 'waiting' }
      if (rows.length > 0) return { ...next, step: 'failed' }
      // It had rows and none of them finished, so somebody took them off the queue.
      if (add.rows.size > 0 && done.length === 0) return { ...next, step: 'idle', current: null }
      if (next.step !== 'matching' || next.found === null) return next
      // Smart queues its first chapters once the sources are measured. The other modes queue only what is
      // released from now on, so the chapters that are there wait for somebody to press Download.
      return { ...next, step: next.mode === 'Smart' ? 'waiting' : 'idle' }
    })
  }

  private withRows(add: FollowedAdd, rows: ReadonlyMap<number, FollowRow>): FollowedAdd {
    const next = { ...add, rows }
    if (add.step === 'ready') return next
    const running = runningRow(next)
    // A row that just finished keeps the bar where it ended until the chapter is announced.
    const current = running ?? (add.current && (rows.get(add.current.id) ?? add.current))
    return withLanded({ ...next, current, step: running ? 'downloading' : add.step })
  }

  /** A chapter file is in the library. */
  landed(seriesId: number, chapter: ReadyChapter): void {
    this.change(seriesId, (add) => (add.step === 'ready' ? add : withLanded({ ...add, landed: [...add.landed, chapter] })))
  }

  undoing(seriesId: number): void {
    this.change(seriesId, (add) => ({ ...add, undo: 'running' }))
  }

  /** Back in the toast with the reason, also when that was closed meanwhile. */
  undoFailed(seriesId: number, reason: string): void {
    const add = this.adds.get(seriesId)
    if (!add) return
    const ready = add.step === 'ready'
    if (!ready && !this.inToast.includes(add)) this.inToast = [...this.inToast, add]
    this.change(seriesId, (now) => ({ ...now, undo: ready ? null : { reason } }))
  }

  /** The series left the library. */
  forget(seriesId: number): void {
    if (!this.adds.delete(seriesId)) return
    this.removed.add(seriesId)
    this.inToast = this.inToast.filter((add) => add.seriesId !== seriesId)
    this.emit()
  }

  /** The toast went. What is still on its way comes back once, when a chapter is ready. */
  leave(): void {
    const left = this.inToast
    this.inToast = []
    for (const add of left) if (add.step === 'ready') this.adds.set(add.seriesId, { ...add, over: true })
    this.emit()
  }

  /** The reader opened this chapter, so nobody has to say that it can be read. */
  opened(chapterId: number): void {
    const add = this.all().find((one) => one.chapter?.id === chapterId)
    if (!add) return
    this.adds.set(add.seriesId, { ...add, over: true, chapter: null })
    this.inToast = this.inToast.filter((one) => one.seriesId !== add.seriesId)
    this.emit()
  }

  /** Somebody else signed in. */
  clear(): void {
    this.adds.clear()
    this.adding.clear()
    this.removed.clear()
    this.early = []
    this.inToast = []
    this.emit()
  }

  marks(): Map<string, FollowedMark> {
    const marks = new Map<string, FollowedMark>()
    for (const add of this.adds.values()) {
      if (add.step === 'ready' ? add.chapter !== null : isOnItsWay(add)) {
        marks.set(add.providerId, add.step === 'ready' ? 'ready' : 'onItsWay')
      }
    }
    for (const providerId of this.adding.values()) marks.set(providerId, 'adding')
    return marks
  }

  private change(seriesId: number, change: (add: FollowedAdd) => FollowedAdd): void {
    const before = this.adds.get(seriesId)
    if (!before) {
      if (this.adding.size > 0 && !this.removed.has(seriesId)) this.early.push({ seriesId, change })
      return
    }
    let after = change(before)
    if (after === before) return
    // The reason belongs to the step it was given in.
    if (after.step !== before.step && typeof after.undo === 'object') after = { ...after, undo: null }
    this.adds.set(seriesId, after)
    if (this.inToast.includes(before)) this.inToast = this.inToast.map((add) => (add === before ? after : add))
    else if (after.step === 'ready' && before.step !== 'ready') this.inToast = [...this.inToast, after]
    this.emit()
  }

  private emit() {
    for (const listener of this.listeners) listener()
  }
}
