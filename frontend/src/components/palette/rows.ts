import type { HomeReadingItem, RecommendationItem } from '../../api/hooks'
import type { SeriesDto } from '../../api/types'
import type { Icon } from '../../lib/icons'
import type { BackgroundOption } from '../../theme-context'

/** A place to go, which can open in another tab, or something to do. */
export type Press = { to: string; state?: unknown } | { act: () => void }

/** What Enter does, in the words of the foot. */
export type Does = 'read' | 'open' | 'series' | 'do' | 'choose'

/** One thing a row can do. A row with several shows them as buttons, and Tab goes from one to the next. */
export interface Part {
  id: string
  label: string
  does: Does
  press: Press
  icon?: Icon
}

/** What stands in the row. */
export type Look =
  | { look: 'cover'; item: HomeReadingItem; line: string }
  | { look: 'best'; series: SeriesDto; line: string | null; alt: string | null }
  | { look: 'series'; series: SeriesDto; line: string; alt: string | null }
  | { look: 'line'; icon: Icon; title: string; line?: string; plain?: boolean }
  | { look: 'action'; icon: Icon; title: string; line?: string }
  | { look: 'catalogue'; item: RecommendationItem; owned: boolean }
  | { look: 'waiting' }
  | { look: 'score'; score: string; word: string; now: boolean }
  | { look: 'ground'; option: BackgroundOption; now: boolean }

export type Section = 'reading' | 'do' | 'pages' | 'catalogue' | null

export type Row = Look & {
  /** What the row is. The chosen row is remembered by it. */
  key: string
  section: Section
  parts: readonly [Part, ...Part[]]
  /** Ctrl Enter, where it is something other than Enter. */
  ctrl?: Press
  /** The chapter the row reads, for loading its first pages ahead. */
  reads?: number
}

/** Where the choice stands: a row and one of its parts. */
export interface Place {
  row: number
  part: number
}

/** The element of one part, for `aria-activedescendant`. */
export const optionId = (listId: string, { row, part }: Place) => `${listId}-${row}-${part}`

export interface MoveKey {
  key: string
  shift?: boolean
}

/**
 * Where a key moves the choice to, or null when it doesn't move it. The covers stand side by side: the
 * arrows to the side go through them while the field is empty, and up and down leave them as one line.
 */
export function moved(
  rows: readonly Row[],
  at: Place,
  { key, shift = false }: MoveKey,
  { rtl = false, empty = false } = {},
): Place | null {
  if (rows.length === 0) return null
  const row = rows[at.row]
  if (key === 'Tab') {
    const part = at.part + (shift ? -1 : 1)
    return row && part >= 0 && part < row.parts.length ? { row: at.row, part } : null
  }
  const covers = rows.filter((r) => r.look === 'cover').length
  if (key === 'ArrowLeft' || key === 'ArrowRight') {
    if (!empty || row?.look !== 'cover') return null
    const next = at.row + ((key === 'ArrowRight') !== rtl ? 1 : -1)
    return { row: Math.min(covers - 1, Math.max(0, next)), part: 0 }
  }
  if (key !== 'ArrowDown' && key !== 'ArrowUp') return null
  const down = key === 'ArrowDown'
  if (covers > 0 && covers < rows.length) {
    if (at.row < covers) return { row: down ? covers : rows.length - 1, part: 0 }
    if (down ? at.row === rows.length - 1 : at.row === covers) return { row: 0, part: 0 }
  }
  const from = at.row < 0 && !down ? 0 : at.row
  return { row: (from + (down ? 1 : -1) + rows.length) % rows.length, part: 0 }
}
