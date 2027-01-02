import { expect, it } from 'vitest'
import { railReach, railStop } from './Rail'

it('counts what is hidden on each side, in reading order', () => {
  expect(railReach(0, 900)).toEqual({ back: false, on: true, backPx: 0, onPx: 900 })
  expect(railReach(900, 900)).toEqual({ back: true, on: false, backPx: 900, onPx: 0 })
  // Right to left the scroller starts at zero and counts down.
  expect(railReach(-300, 900)).toEqual({ back: true, on: true, backPx: 300, onPx: 600 })
})

it('has nothing on either side of a rail that fits', () => {
  expect(railReach(0, 0)).toMatchObject({ back: false, on: false })
})

it('goes a screenful of whole cards, at least two', () => {
  expect(railStop(0, 1, 100, 1000, 5000)).toBe(800)
  expect(railStop(0, 1, 100, 120, 5000)).toBe(200)
  expect(railStop(800, -1, 100, 1000, 5000)).toBe(0)
})

it('adds quick presses up from where the last one leads', () => {
  let at = 0
  for (let i = 0; i < 5; i++) at = railStop(at, 1, 100, 1000, 5000)
  expect(at).toBe(4000)
  expect(railStop(4000, 1, 100, 1000, 4300)).toBe(4300)
})
