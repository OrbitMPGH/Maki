import { describe, expect, it } from 'vitest'
import { seriesProgressVisual } from './status'

const series = {
  monitored: true,
  wantedChapterCount: 72,
  knownChapterCount: 160,
  chapterFileCount: 59,
  readChapterCount: null,
  progressTotal: 72,
  progressHave: 59,
}

describe('chapters whose file was deleted on purpose', () => {
  const cleared = { ...series, progressTotal: 72, progressHave: 72, chapterFileCount: 12, removedChapterCount: 60 }

  it('are not on disk, and nothing waits for them', () => {
    expect(seriesProgressVisual(cleared, false)).toMatchObject({ total: 72, have: 12, complete: false, waiting: 0 })
    const fallback = { ...cleared, progressTotal: 0, progressHave: 0 }
    expect(seriesProgressVisual(fallback, false)).toMatchObject({ total: 72, have: 12, complete: false, waiting: 0 })
  })

  it('still count as read', () => {
    const read = { ...cleared, readChapterCount: 72, progressReadable: 72, progressRead: 72 }
    expect(seriesProgressVisual(read, true)).toMatchObject({ have: 12, read: 72, readPct: 100, unread: 0 })
  })
})

describe('chapters a series still waits for', () => {
  it('is what is wanted and has no file', () => {
    expect(seriesProgressVisual(series, false).waiting).toBe(13)
    expect(seriesProgressVisual({ ...series, progressHave: 72 }, false).waiting).toBe(0)
  })

  it('is nothing on a series nobody monitors', () => {
    expect(seriesProgressVisual({ ...series, monitored: false }, false).waiting).toBe(0)
  })

  it('is nothing when no chapter is wanted, though chapters are listed', () => {
    const none = { ...series, wantedChapterCount: 0, chapterFileCount: 0, progressTotal: 0, progressHave: 0 }
    expect(seriesProgressVisual(none, false)).toMatchObject({ nothingWanted: true, waiting: 0 })
  })
})
