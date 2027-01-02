export type SavePhase = 'idle' | 'saving' | 'saved' | 'failed'

export interface InstantSaverState<T> {
  phase: SavePhase
  /** Shown in place of the stored value: always while a save is under way, then until the stored value moves. */
  shown: { value: T; settled: boolean; base: T } | null
  error: unknown
  canUndo: boolean
}

export interface InstantSaverOptions<T> {
  /** The value as it is stored now. */
  value: T
  save: (value: T) => unknown
  /** Waits this long after the last change before saving, for a control that is pressed several times in a row. */
  settleMs: number
  /** How long "Saved" stays. Asked when it shows, so a changed Notification timing counts at once. */
  linger: () => number
  /**
   * Runs once per save that ends, not for the ones a later change replaced. `seen` is false when the
   * control has gone by then, so nothing on the page shows the outcome.
   */
  onSettled: (ok: boolean, seen: boolean, error?: unknown) => void
}

/** A save that takes longer than this says so. */
export const SAVING_AFTER_MS = 400

const same = (a: unknown, b: unknown) =>
  Object.is(a, b) || (typeof a === 'object' && typeof b === 'object' && JSON.stringify(a) === JSON.stringify(b))

const isPromise = (value: unknown): value is PromiseLike<unknown> =>
  typeof (value as PromiseLike<unknown> | undefined)?.then === 'function'

export function shownValue<T>(state: InstantSaverState<T>, stored: T): T {
  const { shown } = state
  if (!shown || (shown.settled && !same(stored, shown.base))) return stored
  return shown.value
}

/**
 * Saves one setting as it changes. One request at a time: a change made while one is on its way is
 * sent when that one has answered, so the last value always wins, whatever order the network keeps.
 * Lives outside React, so a change still saves when its card unmounts first.
 */
export class InstantSaver<T> {
  state: InstantSaverState<T> = { phase: 'idle', shown: null, error: undefined, canUndo: false }

  private listeners = new Set<() => void>()
  /** What the server holds, as far as this control knows. */
  private confirmed: T
  /** Where Undo goes back to. */
  private before: T
  private attempted: T
  private undoable = true
  /** A save of the present run of changes has gone through. */
  private stored = false
  private running = false
  private held = false
  private settleTimer: number | undefined
  private slowTimer: number | undefined
  private lingerTimer: number | undefined
  private latest: InstantSaverOptions<T>

  constructor(options: InstantSaverOptions<T>) {
    this.latest = options
    this.confirmed = this.before = this.attempted = options.value
  }

  get options() {
    return this.latest
  }

  set options(options: InstantSaverOptions<T>) {
    this.latest = options
    if (this.outdated(this.state.shown)) this.set({})
  }

  subscribe = (listener: () => void) => {
    this.listeners.add(listener)
    return () => {
      this.listeners.delete(listener)
    }
  }

  getState = () => this.state

  change = (next: T) => this.request(next, true)

  undo = () => {
    // Something else on the page already put the old value back.
    if (same(this.before, shownValue(this.state, this.options.value))) this.set({ phase: 'idle', canUndo: false })
    else this.request(this.before, false)
  }

  retry = () => this.request(this.attempted, true)

  /** The pointer or focus is on the cue, so it stays. */
  hold = () => {
    this.held = true
    window.clearTimeout(this.lingerTimer)
  }

  release = () => {
    this.held = false
    if (this.state.phase === 'saved') this.startLinger()
  }

  /** The control is going away: a change still waiting is sent now. */
  flush = () => {
    window.clearTimeout(this.lingerTimer)
    if (this.settleTimer !== undefined) this.send()
  }

  /**
   * The stored value has moved since the save, so it speaks for itself from then on. Kept any longer,
   * the old choice would show again once another control or the server puts the first value back.
   */
  private outdated(shown: InstantSaverState<T>['shown']) {
    return shown !== null && shown.settled && !same(this.options.value, shown.base)
  }

  private set(patch: Partial<InstantSaverState<T>>) {
    this.state = { ...this.state, ...patch }
    if (this.outdated(this.state.shown)) this.state.shown = null
    for (const listener of this.listeners) listener()
  }

  private request(next: T, undoable: boolean) {
    const current = shownValue(this.state, this.options.value)
    if (same(next, current)) return
    if (!this.running && this.settleTimer === undefined) {
      this.before = this.confirmed = current
      this.stored = false
    }
    this.undoable = undoable
    this.held = false
    window.clearTimeout(this.lingerTimer)
    window.clearTimeout(this.settleTimer)
    this.settleTimer = undefined
    this.set({
      phase: this.state.phase === 'saving' ? 'saving' : 'idle',
      shown: { value: next, settled: false, base: this.options.value },
      error: undefined,
      canUndo: false,
    })
    if (this.options.settleMs > 0 && undoable) {
      this.settleTimer = window.setTimeout(this.send, this.options.settleMs)
    } else this.send()
  }

  private send = () => {
    window.clearTimeout(this.settleTimer)
    this.settleTimer = undefined
    if (this.running || !this.state.shown) return
    const { value, base } = this.state.shown
    if (same(value, this.confirmed)) {
      this.finish(base)
      return
    }
    this.running = true
    if (this.slowTimer === undefined) {
      this.slowTimer = window.setTimeout(() => this.set({ phase: 'saving' }), SAVING_AFTER_MS)
    }
    let result: unknown
    try {
      result = this.options.save(value)
    } catch (error) {
      this.answered(value, base, false, error)
      return
    }
    if (isPromise(result)) {
      result.then(
        () => this.answered(value, base, true),
        (error: unknown) => this.answered(value, base, false, error),
      )
    } else this.answered(value, base, true)
  }

  private answered(value: T, base: T, ok: boolean, error?: unknown) {
    this.running = false
    if (ok) {
      this.confirmed = value
      this.stored = true
    }
    // More presses are coming; the save after them has the last word.
    if (this.settleTimer !== undefined) {
      this.stopSaving()
      return
    }
    if (this.state.shown && !same(this.state.shown.value, value)) {
      this.send()
      return
    }
    if (ok) this.finish(base)
    else {
      this.attempted = value
      this.stopSaving()
      this.set({ phase: 'failed', shown: { value: this.confirmed, settled: true, base }, error, canUndo: false })
      this.options.onSettled(false, this.listeners.size > 0, error)
    }
  }

  private finish(base: T) {
    this.stopSaving()
    const shown = { value: this.confirmed, settled: true, base }
    // Pressed up and back down again before anything was sent: there is nothing to report.
    if (!this.stored) {
      this.set({ phase: 'idle', shown })
      return
    }
    this.set({ phase: 'saved', shown, canUndo: this.undoable && !same(this.before, this.confirmed) })
    this.startLinger()
    this.options.onSettled(true, this.listeners.size > 0)
  }

  private stopSaving() {
    window.clearTimeout(this.slowTimer)
    this.slowTimer = undefined
  }

  private startLinger() {
    window.clearTimeout(this.lingerTimer)
    const ms = this.options.linger()
    if (this.held || ms === Infinity) return
    this.lingerTimer = window.setTimeout(() => this.set({ phase: 'idle', canUndo: false }), ms)
  }
}
