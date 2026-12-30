import type { RecommendationItem } from '../../api/hooks'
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
  | { look: 'best'; series: SeriesDto; line: string | null; alt: string | null }
  | { look: 'series'; series: SeriesDto; line: string; alt: string | null }
  | { look: 'line'; icon: Icon; title: string; line?: string; plain?: boolean }
  | { look: 'action'; icon: Icon; title: string; line?: string }
  | { look: 'catalogue'; item: RecommendationItem; owned: boolean }
  | { look: 'waiting' }
  | { look: 'score'; score: string; word: string; now: boolean }
  | { look: 'ground'; option: BackgroundOption; now: boolean }

export type Section = 'pages' | 'do' | 'catalogue' | null

export type Row = Look & {
  /** What the row is. The chosen row is remembered by it. */
  key: string
  section: Section
  parts: readonly [Part, ...Part[]]
  /** Ctrl Enter, where it is something other than Enter. */
  ctrl?: { does: Does; press: Press }
  /** The chapter its `read` part opens, for loading the first pages ahead. */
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

/** Where a key moves the choice to, or null when it doesn't move it. */
export function moved(rows: readonly Row[], at: Place, { key, shift = false }: MoveKey): Place | null {
  if (rows.length === 0) return null
  const row = rows[at.row]
  if (key === 'Tab') {
    const part = at.part + (shift ? -1 : 1)
    return row && part >= 0 && part < row.parts.length ? { row: at.row, part } : null
  }
  if (key !== 'ArrowDown' && key !== 'ArrowUp') return null
  const down = key === 'ArrowDown'
  const from = at.row < 0 && !down ? 0 : at.row
  return { row: (from + (down ? 1 : -1) + rows.length) % rows.length, part: 0 }
}
