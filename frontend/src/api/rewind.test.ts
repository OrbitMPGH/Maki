import { expect, it } from 'vitest'
import { yearToPlay } from './rewind'

it('plays the year that just ended until the middle of January', () => {
  const on = (month: number, day: number) => new Date(2027, month - 1, day)
  expect(yearToPlay([2027, 2026], on(1, 2))).toBe(2026)
  expect(yearToPlay([2026], on(1, 15))).toBe(2026)
  expect(yearToPlay(undefined, on(1, 2))).toBe(2026)
  // Nothing was read in it.
  expect(yearToPlay([2027], on(1, 2))).toBe(2027)
  expect(yearToPlay([2027, 2026], on(1, 16))).toBe(2027)
  expect(yearToPlay([2027, 2026], on(12, 24))).toBe(2027)
})
