/**
 * The time left on an Undo toast. The toast closes when it runs out and the ring on the button draws
 * it, so the two cannot disagree. It stands still while anything holds it: the pointer or the focus on
 * the toast, a hidden tab. A total of Infinity never runs.
 */
export class UndoClock {
  readonly total: number
  private left: number
  private since: number | null = null
  private timer: ReturnType<typeof setTimeout> | undefined
  private stopped = false
  private readonly holds = new Set<string>()
  private readonly listeners = new Set<() => void>()
  private readonly onEnd: () => void
  private readonly now: () => number

  constructor(total: number, onEnd: () => void, now: () => number = () => performance.now()) {
    this.total = total
    this.left = total
    this.onEnd = onEnd
    this.now = now
    this.run()
  }

  get running(): boolean {
    return this.since !== null
  }

  get remaining(): number {
    return this.since === null ? this.left : Math.max(0, this.left - (this.now() - this.since))
  }

  /** `by` names who holds it, so the pointer leaving does not let go for the focus. */
  hold(by: string) {
    this.holds.add(by)
    if (!this.running) return
    this.pause()
    this.emit()
  }

  release(by: string) {
    if (!this.holds.delete(by) || this.holds.size > 0) return
    this.run()
    this.emit()
  }

  /** The full time again. What holds it goes on holding it. */
  restart() {
    if (this.stopped) return
    this.pause()
    this.left = this.total
    this.run()
    this.emit()
  }

  stop() {
    this.stopped = true
    this.pause()
    this.emit()
  }

  subscribe(listener: () => void): () => void {
    this.listeners.add(listener)
    return () => {
      this.listeners.delete(listener)
    }
  }

  private pause() {
    this.left = this.remaining
    this.since = null
    clearTimeout(this.timer)
  }

  private run() {
    if (this.stopped || this.running || this.holds.size > 0 || !Number.isFinite(this.total)) return
    this.since = this.now()
    this.timer = setTimeout(() => {
      this.stop()
      this.left = 0
      this.onEnd()
    }, this.left)
  }

  private emit() {
    for (const listener of this.listeners) listener()
  }
}
