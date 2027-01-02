import type { SeriesEnding } from '../../api/types'
import type { ReadTimeEstimate } from './SeriesReadingPanel'

export interface ReadingFoot {
  finishedAt: string | null
  estimate: ReadTimeEstimate | null
}

/** The reading progress of a series as its page draws it (pages/series/useReadingReturn.ts). */
export interface ReadingShown {
  /** Null without read tracking. */
  read: number | null
  readable: number
  /** The count before, while the page moves on from it. Null at rest. */
  from: number | null
  /** Set for a finished series, and for one being read again. */
  ending: SeriesEnding | null
  /**
   * How far the moment of a finished series is: 0 the bar fills, 1 its tick, 2 the panel's rows and the
   * buttons, 3 everything. 3 at rest.
   */
  stage: 0 | 1 | 2 | 3
  /** That moment is under way. */
  finishing: boolean
  continueAt: { chapterId: number; page: number } | null
  readName: string
  nextChapter: string | null
  /** The button's names before, while it changes. */
  was: { readName: string; nextChapter: string | null } | null
  /** What the panel's last line says beside the first day. */
  foot: ReadingFoot
  /** What it says is from before the reader, so the button asks where to go when it is pressed. */
  held: boolean
  /** Ends the movement at once. */
  skip: () => void
}
