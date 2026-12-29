import type { RenderedRow } from './ChapterTableBody'

const holds = (row: RenderedRow, id: number) =>
  row.kind === 'chapter'
    ? row.chapter.id === id
    : row.kind === 'span'
      ? row.rows.some((c) => c.id === id)
      : row.collapsed && row.group.chapters.some((c) => c.id === id)

/**
 * The row the table draws a chapter in: its own, or that of the folded season or closed volume it is
 * in. Null when the list leaves it out.
 */
export function rowOfChapter(rows: readonly RenderedRow[], id: number | null | undefined): number | null {
  if (id == null) return null
  const index = rows.findIndex((row) => holds(row, id))
  return index < 0 ? null : index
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
