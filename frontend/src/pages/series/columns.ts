import type { RefObject } from 'react'
import type { HidableChapterColumn } from '../../components/series/chapterTable'
import type { ColumnSpec } from '../../lib/useColumnWidths'

export const CHAPTER_HIDDEN_COLUMNS_STORAGE_KEY = 'series-chapter-hidden-columns'
export const CHAPTER_COLUMNS_STORAGE_KEY = 'series-chapter-columns'
const CHAPTER_COLUMNS = {
  chapter: { width: 200, min: 110 },
  released: { width: 128, min: 90 },
  source: { width: 220, min: 100 },
  status: { width: 240, min: 140 },
}
// The Wanted and actions columns hold fixed-size controls, and Title takes whatever is left, down
// to this much before the rows turn into two-line list rows instead.
export const CHAPTER_WANTED_COLUMN_WIDTH = 80
export const CHAPTER_ACTIONS_COLUMN_WIDTH = 132
const CHAPTER_FIXED_COLUMNS_WIDTH = CHAPTER_WANTED_COLUMN_WIDTH + CHAPTER_ACTIONS_COLUMN_WIDTH
export const CHAPTER_TITLE_MIN_WIDTH = 220
type ChapterColumn = keyof typeof CHAPTER_COLUMNS
/** What the Chapter column needs over its default width, for a name and the anime pills after it. */
export const chapterColumnExtra = (needs: number) => Math.max(0, needs - CHAPTER_COLUMNS.chapter.width)
const CHAPTER_COLUMN_KEYS = Object.keys(CHAPTER_COLUMNS) as ChapterColumn[]
const CHAPTER_COLUMN_MAX = 640
/**
 * Full shows every column, compact sheds Released, list turns rows into two-line list rows. Released
 * goes first because it is the one column nothing on the page acts on: Source and Status are what
 * downloads and upgrades are decided from, and the actions need the room.
 */
export type ChapterLayout = 'full' | 'compact' | 'list'
const CHAPTER_SHED_COLUMN: ChapterColumn = 'released'
export type HiddenChapterColumns = ReadonlySet<HidableChapterColumn>
export const NO_HIDDEN_COLUMNS: HiddenChapterColumns = new Set()
// Columns the reader hid never count towards the width a layout needs, so hiding some lets the full
// layout hold in a narrower panel. The auto-shed of Released on top of that is unchanged.
export const shownChapterColumns = (layout: ChapterLayout, hidden: HiddenChapterColumns = NO_HIDDEN_COLUMNS) =>
  CHAPTER_COLUMN_KEYS.filter(
      (key) => !hidden.has(key as HidableChapterColumn) && !(layout === 'compact' && key === CHAPTER_SHED_COLUMN),
  )
const chapterColumnsWidthFor = (
  widths: Record<ChapterColumn, number>,
  layout: ChapterLayout,
  hidden: HiddenChapterColumns = NO_HIDDEN_COLUMNS,
) =>
  CHAPTER_FIXED_COLUMNS_WIDTH +
  (hidden.has('title') ? 0 : CHAPTER_TITLE_MIN_WIDTH) +
  shownChapterColumns(layout, hidden).reduce((sum, key) => sum + widths[key], 0)
// Off the default widths, never the dragged ones: a column dragged wide used to tip the table into
// list rows, which have no header to drag it back from.
const CHAPTER_DEFAULT_WIDTHS = Object.fromEntries(
    CHAPTER_COLUMN_KEYS.map((key) => [key, CHAPTER_COLUMNS[key].width]),
) as Record<ChapterColumn, number>
const chapterFullMinWidth = (hidden: HiddenChapterColumns) => chapterColumnsWidthFor(CHAPTER_DEFAULT_WIDTHS, 'full', hidden)
const chapterCompactMinWidth = (hidden: HiddenChapterColumns) => chapterColumnsWidthFor(CHAPTER_DEFAULT_WIDTHS, 'compact', hidden)
// The layout was picked because the panel holds at least this much, so a table never needs to
// scroll sideways in it. Widths stored from a wider window stay as preferences the browser can
// squeeze rather than a floor that pushes the table past the panel.
export const chapterTableMinWidthFor = (
  widths: Record<ChapterColumn, number>,
  layout: ChapterLayout,
  hidden: HiddenChapterColumns = NO_HIDDEN_COLUMNS,
) =>
  Math.min(
      chapterColumnsWidthFor(widths, layout, hidden),
      layout === 'full' ? chapterFullMinWidth(hidden) : chapterCompactMinWidth(hidden),
  )
export const chapterLayoutFor = (
  panelWidth: number,
  hidden: HiddenChapterColumns = NO_HIDDEN_COLUMNS,
  extra = 0,
): ChapterLayout =>
  panelWidth === 0 || panelWidth >= chapterFullMinWidth(hidden) + extra
      ? 'full'
      : panelWidth >= chapterCompactMinWidth(hidden) + extra ? 'compact' : 'list'

export type ChapterColumnRoom = {
  panel: number
  layout: ChapterLayout
  widths: Record<ChapterColumn, number> | null
  hidden: HiddenChapterColumns
}
/**
 * Column specs whose max is whatever the panel has left once every other shown column has its
 * width, so a drag can't push the table wider than the panel. Read at drag time from `room`, which
 * the page keeps current without re-rendering on every pixel of a window resize.
 */
export const chapterColumnSpecsWithin = (room: RefObject<ChapterColumnRoom>) =>
  Object.fromEntries(
      CHAPTER_COLUMN_KEYS.map((key): [ChapterColumn, ColumnSpec] => [key, {
        ...CHAPTER_COLUMNS[key],
        get max() {
          const { panel, layout, widths, hidden } = room.current
          if (panel === 0 || layout === 'list' || !widths) return CHAPTER_COLUMN_MAX
          const others = shownChapterColumns(layout, hidden).reduce((sum, k) => (k === key ? sum : sum + widths[k]), 0)
          const titleMin = hidden.has('title') ? 0 : CHAPTER_TITLE_MIN_WIDTH
          const left = Math.floor(panel - CHAPTER_FIXED_COLUMNS_WIDTH - titleMin - others)
          return Math.min(CHAPTER_COLUMN_MAX, Math.max(CHAPTER_COLUMNS[key].min, left))
        },
      }]),
  ) as Record<ChapterColumn, ColumnSpec>
