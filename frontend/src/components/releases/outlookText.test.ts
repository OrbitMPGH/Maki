import { describe, expect, it } from 'vitest'
import { everythingListed, expectsMore } from './outlookText'

const series = { status: 'Completed', totalChapters: 62, lastChapterNumber: 62, knownChapterCount: 62 }

describe('everythingListed', () => {
  it.each([
    ['the last number reaches the total', { knownChapterCount: 60 }, true],
    ['the count reaches it, extras included', { lastChapterNumber: 60 }, true],
    ['neither reaches it', { lastChapterNumber: 60, knownChapterCount: 61 }, false],
    ['it still runs', { status: 'Ongoing' }, false],
    ['the total is unknown', { totalChapters: null }, false],
    ['nothing is listed', { lastChapterNumber: null, knownChapterCount: 0 }, false],
  ])('when %s', (_, change, listed) => {
    expect(everythingListed({ ...series, ...change })).toBe(listed)
  })
})

describe('expectsMore', () => {
  it.each([
    [{ state: 'Unknown', announcedAt: null }, false],
    [{ state: 'Unknown', announcedAt: '2026-12-30T00:00:00Z' }, true],
    [{ state: 'Expected', announcedAt: null }, true],
    [{ state: 'Late', announcedAt: null }, true],
  ] as const)('%o is %s', (outlook, more) => {
    expect(expectsMore(outlook)).toBe(more)
  })
})
