import { expect, it } from 'vitest'
import { searchableCount } from './chapterCounts'

it.each([
  ['wanted chapters without a file', { wantedChapterCount: 20, chapterFileCount: 12, progressTotal: 20, progressHave: 12 }, 8],
  ['nothing for a series that wants nothing', { wantedChapterCount: 0, chapterFileCount: 0, progressTotal: 0, progressHave: 0 }, 0],
  ['not those deleted on purpose', { wantedChapterCount: 20, chapterFileCount: 12, removedChapterCount: 5, progressTotal: 20, progressHave: 17 }, 3],
  ['not those read with Wanted off', { wantedChapterCount: 20, chapterFileCount: 12, progressTotal: 18, progressHave: 12 }, 6],
  ['the wanted total on a row without progress counts', { wantedChapterCount: 20, chapterFileCount: 12, removedChapterCount: 1 }, 7],
])('searches for %s', (_, series, expected) => {
  expect(searchableCount(series)).toBe(expected)
})
