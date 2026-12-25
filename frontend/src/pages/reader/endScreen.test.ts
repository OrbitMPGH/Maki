import { describe, expect, it } from 'vitest'
import { skippedChapters } from './endScreen'

describe('skippedChapters', () => {
  it.each([
    [13, 15, [14, 14]],
    [19, 22, [20, 21]],
    [13.5, 15, [14, 14]],
    [13, 14.5, [14, 14]],
    [13, 15.1, [14, 14]],
  ])('%s to %s skips', (current, next, gap) => {
    expect(skippedChapters(current, next)).toEqual(gap)
  })

  it.each([
    [13, 14],
    [13, 13.5],
    [13.5, 14],
    [13, 14.1],
    [1.2, 2.1],
    [14.1, 14.3],
    [15, 14],
    [null, 15],
    [13, null],
    [13, undefined],
  ])('%s to %s does not', (current, next) => {
    expect(skippedChapters(current, next)).toBeNull()
  })

  it('leaves out chapters that are on disk but switched off', () => {
    expect(skippedChapters(13, 15, [14])).toBeNull()
    expect(skippedChapters(13, 18, [14, 17])).toEqual([15, 16])
  })
})
