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
