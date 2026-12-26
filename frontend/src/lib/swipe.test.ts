import { expect, test } from 'vitest'
import { swipeGoesThrough, swipeIntent, swipeMayStart, swipeTravel } from './swipe'

test('the first ten pixels decide whether a finger swipes or scrolls', () => {
  expect(swipeIntent(-6, 3, false)).toBe('wait')
  expect(swipeIntent(-12, 3, false)).toBe('take')
  expect(swipeIntent(-3, 12, false)).toBe('leave')
  expect(swipeIntent(-10, 9, false)).toBe('leave')
})

test('only toward the start edge, which is the right one in a right-to-left language', () => {
  expect(swipeIntent(12, 0, false)).toBe('leave')
  expect(swipeIntent(12, 0, true)).toBe('take')
  expect(swipeIntent(-12, 0, true)).toBe('leave')
  expect(swipeTravel(-40, false)).toBe(40)
  expect(swipeTravel(40, true)).toBe(40)
})

test('a touch at either edge of the window is left to the system', () => {
  expect(swipeMayStart(23, 390)).toBe(false)
  expect(swipeMayStart(24, 390)).toBe(true)
  expect(swipeMayStart(366, 390)).toBe(true)
  expect(swipeMayStart(367, 390)).toBe(false)
})

test('past 40% of the row it goes, and so does a quick flick, but not a twitch', () => {
  expect(swipeGoesThrough(144, 360, 0)).toBe(false)
  expect(swipeGoesThrough(145, 360, 0)).toBe(true)
  expect(swipeGoesThrough(60, 360, 0.6)).toBe(true)
  expect(swipeGoesThrough(60, 360, 0.3)).toBe(false)
  expect(swipeGoesThrough(20, 360, 2)).toBe(false)
})
