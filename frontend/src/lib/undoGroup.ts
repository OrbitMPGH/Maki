import { errorText } from '../api/errorText'

/** How a toast went without Undo. */
export type KeptBy = 'closed' | 'timeout'

export interface UndoEntry {
  name: string
  covers: readonly (string | null | undefined)[]
  /** Throws or rejects when it could not be undone. */
  undo: () => unknown
  /** Runs once when the toast goes any other way. */
  keep?: (by: KeptBy) => void
}

export type UndoPhase = 'open' | 'undoing' | 'failed' | 'settled'

/**
 * What one Undo toast takes back: one action, or several of the same kind that joined it. Settles
 * once: each entry gets `undo` or `keep`, never both.
 */
export class UndoGroup {
  entries: UndoEntry[]
  phase: UndoPhase = 'open'
  /** How many came back so far, once some of them failed. */
  restored = 0
  /** Why the first failure of the last try failed. */
  reason = ''
  private readonly onChange: () => void

  constructor(entries: readonly UndoEntry[], onChange: () => void) {
    this.entries = [...entries]
    this.onChange = onChange
  }

  /** False once the toast is being undone or has settled: these then need a toast of their own. */
  join(...entries: UndoEntry[]): boolean {
    if (this.phase !== 'open') return false
    this.entries = [...this.entries, ...entries]
    this.onChange()
    return true
  }

  /**
   * Newest first and one at a time: an undo of recommendation feedback quotes the revision its action
   * left, so two for one title only work in that order. What fails stays for another try.
   */
  async undo(): Promise<void> {
    if (this.phase !== 'open' && this.phase !== 'failed') return
    this.phase = 'undoing'
    this.reason = ''
    this.onChange()
    const failed: UndoEntry[] = []
    for (const entry of [...this.entries].reverse()) {
      try {
        await entry.undo()
        this.restored++
      } catch (error) {
        this.reason ||= errorText(error)
        failed.unshift(entry)
      }
    }
    if (failed.length > 0) this.entries = failed
    this.phase = failed.length > 0 ? 'failed' : 'settled'
    this.onChange()
  }

  /** After a failed undo it keeps what did not come back. */
  keep(by: KeptBy) {
    if (this.phase !== 'open' && this.phase !== 'failed') return
    this.phase = 'settled'
    for (const entry of this.entries) entry.keep?.(by)
  }
}

/** The name to show for a group: the first, and how many more there are. */
export function namesOf(entries: readonly UndoEntry[]): { first: string; more: number } {
  return { first: entries[0]?.name ?? '', more: entries.length - 1 }
}

/** Up to three covers, each once, newest on top. */
export function coversOf(entries: readonly UndoEntry[]): string[] {
  const covers = entries.flatMap((entry) => entry.covers).filter((cover): cover is string => !!cover)
  return [...new Set(covers)].slice(-3)
}
