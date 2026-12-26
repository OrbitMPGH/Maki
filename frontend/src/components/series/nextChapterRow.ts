import type { RenderedRow } from './ChapterTableBody'

/** Where the table draws a chapter: its page, from 1, and the row on that page. */
export interface ChapterPlace {
  page: number
  index: number
}

const holds = (row: RenderedRow, id: number) =>
  row.kind === 'chapter'
    ? row.chapter.id === id
    : row.kind === 'span'
      ? row.rows.some((c) => c.id === id)
      : row.collapsed && row.group.chapters.some((c) => c.id === id)

/** A chapter inside a folded season or a collapsed volume is at that row. Null when the filter or the search hides it. */
export function placeOfChapter(pages: readonly RenderedRow[][], id: number | null): ChapterPlace | null {
  if (id === null) return null
  for (const [page, rows] of pages.entries()) {
    const index = rows.findIndex((row) => holds(row, id))
    if (index >= 0) return { page: page + 1, index }
  }
  return null
}

/** The chapter the table opens at, or null when it opens at its start. */
export function openingChapter({
  next,
  started,
  named,
  restored,
}: {
  /** The next chapter to read; null once the series is read to the end. */
  next: number | null
  started: boolean
  /** Something on the page is leading to a chapter of its own. */
  named: boolean
  /** Back brought the reader here, with the place they had scrolled to. */
  restored: boolean
}): number | null {
  return started && !named && !restored ? next : null
}

/** The page on show: the one the reader chose, else the one that holds the chapter the table opens at. */
export function openPage(chosen: number | null, pages: readonly RenderedRow[][], opening: number | null): number {
  return chosen ?? placeOfChapter(pages, opening)?.page ?? 1
}
