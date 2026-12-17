import { describe, expect, it } from 'vitest'
import { webtoonFromSizes } from '../pages/reader/pageShape'

const TALL: readonly [number, number] = [800, 2400]
const NORMAL: readonly [number, number] = [800, 1200]

describe('webtoonFromSizes', () => {
  it('returns undefined when sizes are missing or empty', () => {
    expect(webtoonFromSizes(undefined, 0)).toBeUndefined()
    expect(webtoonFromSizes(null, 0)).toBeUndefined()
    expect(webtoonFromSizes([], 0)).toBeUndefined()
    expect(webtoonFromSizes([null, null, null, null], 0)).toBeUndefined()
  })

  it('decides when every sampled page has a size', () => {
    expect(webtoonFromSizes([TALL, TALL, TALL, NORMAL], 0)).toBe(true)
    expect(webtoonFromSizes([TALL, TALL, NORMAL, NORMAL], 0)).toBe(false)
    expect(webtoonFromSizes([NORMAL, NORMAL, NORMAL, NORMAL], 0)).toBe(false)
  })

  it('falls back to undefined when unknown pages in the sample could still flip the verdict', () => {
    // 1 tall + 3 unknown could end up 1/4 tall (not webtoon) or 4/4 tall (webtoon).
    expect(webtoonFromSizes([TALL, null, null, null], 0)).toBeUndefined()
    // 2 tall + 2 unknown could end up 2/4 (false) or 4/4 (true).
    expect(webtoonFromSizes([TALL, TALL, null, null], 0)).toBeUndefined()
    // 1 normal + 3 unknown could end up 3/4 tall (true) or 0/4 tall (false).
    expect(webtoonFromSizes([NORMAL, null, null, null], 0)).toBeUndefined()
    // 2 tall + 1 normal + 1 unknown could end up 2/4 (false) or 3/4 (true).
    expect(webtoonFromSizes([TALL, TALL, NORMAL, null], 0)).toBeUndefined()
  })

  it('decides on a partial sample once unknown pages can no longer change the majority', () => {
    // 3 tall + 1 unknown is at least 3/4 tall regardless of the unknown page.
    expect(webtoonFromSizes([TALL, TALL, TALL, null], 0)).toBe(true)
    // 2 normal + 2 unknown is at most 2/4 tall, which can never be a strict majority.
    expect(webtoonFromSizes([NORMAL, NORMAL, null, null], 0)).toBe(false)
    // 1 tall + 2 normal + 1 unknown is at most 2/4 tall.
    expect(webtoonFromSizes([TALL, NORMAL, NORMAL, null], 0)).toBe(false)
  })

  it('samples from the requested offset, clamped to the end of the chapter', () => {
    expect(webtoonFromSizes([NORMAL, NORMAL, TALL, TALL, TALL, TALL], 4)).toBe(true)
    expect(webtoonFromSizes([TALL, TALL, TALL, TALL, NORMAL, NORMAL], 0)).toBe(true)
  })
})
