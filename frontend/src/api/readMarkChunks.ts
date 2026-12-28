import type { ReadMark } from './reader'

/** The most chapters one request may mark or put back (`ReaderController.MaxBulkChapters`). */
export const MAX_BULK_CHAPTERS = 2000

export interface MarkAnswer {
  updated: number
  before: ReadMark[]
}

function chunksOf<T>(items: readonly T[]): T[][] {
  const chunks: T[][] = []
  for (let i = 0; i < items.length; i += MAX_BULK_CHAPTERS) chunks.push(items.slice(i, i + MAX_BULK_CHAPTERS))
  return chunks
}

/**
 * One bulk change in as many requests as it takes, answered as one. When a later request fails, what
 * the earlier ones changed is put back, since a failed change offers no Undo.
 */
export async function markInChunks(
  chapterIds: readonly number[],
  mark: (chapterIds: number[]) => Promise<MarkAnswer>,
  restore: (marks: ReadMark[]) => Promise<unknown>,
): Promise<MarkAnswer> {
  const done: MarkAnswer = { updated: 0, before: [] }
  try {
    for (const chunk of chunksOf(chapterIds)) {
      const { updated, before } = await mark(chunk)
      done.updated += updated
      done.before.push(...before)
    }
  } catch (error) {
    await restoreInChunks(done.before, restore).catch(() => {})
    throw error
  }
  return done
}

/** Safe to send again after a failure: the server leaves alone what is already back. */
export async function restoreInChunks(marks: readonly ReadMark[], restore: (marks: ReadMark[]) => Promise<unknown>): Promise<void> {
  for (const chunk of chunksOf(marks)) await restore(chunk)
}
