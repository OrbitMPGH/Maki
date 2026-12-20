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
    expect(webtoonFromSizes([TALL, null, null, null], 0)).toBeUndefined()
    expect(webtoonFromSizes([TALL, TALL, null, null], 0)).toBeUndefined()
    expect(webtoonFromSizes([NORMAL, null, null, null], 0)).toBeUndefined()
    expect(webtoonFromSizes([TALL, TALL, NORMAL, null], 0)).toBeUndefined()
  })
  it('decides on a partial sample once unknown pages can no longer change the majority', () => {
    expect(webtoonFromSizes([TALL, TALL, TALL, null], 0)).toBe(true)
    expect(webtoonFromSizes([NORMAL, NORMAL, null, null], 0)).toBe(false)
    expect(webtoonFromSizes([TALL, NORMAL, NORMAL, null], 0)).toBe(false)
  })
  it('samples from the requested offset, clamped to the end of the chapter', () => {
    expect(webtoonFromSizes([NORMAL, NORMAL, TALL, TALL, TALL, TALL], 4)).toBe(true)
    expect(webtoonFromSizes([TALL, TALL, TALL, TALL, NORMAL, NORMAL], 0)).toBe(true)
  })
})
