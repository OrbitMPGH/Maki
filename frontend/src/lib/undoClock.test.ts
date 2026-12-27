import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { setA11yPref, toastDuration } from './a11yPrefs'
import { UndoClock } from './undoClock'

const ended = vi.fn()

beforeEach(() => {
  ended.mockClear()
  vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'performance'] })
})

afterEach(() => {
  vi.useRealTimers()
  setA11yPref('toastTiming', 'standard')
})

it('ends once, when nothing is left', () => {
  const clock = new UndoClock(1000, ended)
  vi.advanceTimersByTime(999)
  expect(ended).not.toHaveBeenCalled()
  vi.advanceTimersByTime(1)
  expect(ended).toHaveBeenCalledOnce()
  expect(clock.remaining).toBe(0)
  expect(clock.running).toBe(false)
  clock.restart()
  vi.advanceTimersByTime(5000)
  expect(ended).toHaveBeenCalledOnce()
})

it('stands still while held and goes on from there', () => {
  const clock = new UndoClock(1000, ended)
  vi.advanceTimersByTime(400)
  clock.hold('pointer')
  vi.advanceTimersByTime(60_000)
  expect(clock.remaining).toBe(600)
  clock.release('pointer')
  vi.advanceTimersByTime(599)
  expect(ended).not.toHaveBeenCalled()
  vi.advanceTimersByTime(1)
  expect(ended).toHaveBeenCalledOnce()
})

it('waits for everything that holds it', () => {
  const clock = new UndoClock(1000, ended)
  clock.hold('pointer')
  clock.hold('focus')
  clock.release('pointer')
  expect(clock.running).toBe(false)
  clock.release('focus')
  expect(clock.running).toBe(true)
})

it('starts again in full for a join, and stays held if it was', () => {
  const clock = new UndoClock(1000, ended)
  vi.advanceTimersByTime(900)
  clock.restart()
  expect(clock.remaining).toBe(1000)
  vi.advanceTimersByTime(300)
  clock.hold('pointer')
  clock.restart()
  expect(clock.running).toBe(false)
  expect(clock.remaining).toBe(1000)
})

it('takes its total from Notification timing', () => {
  setA11yPref('toastTiming', 'longer')
  const clock = new UndoClock(toastDuration(6000, 30_000), ended)
  vi.advanceTimersByTime(74_999)
  expect(clock.running).toBe(true)
  vi.advanceTimersByTime(1)
  expect(ended).toHaveBeenCalledOnce()
})

it('never runs for a toast that stays until dismissed', () => {
  setA11yPref('toastTiming', 'persist')
  const clock = new UndoClock(toastDuration(6000, 30_000), ended)
  expect(clock.running).toBe(false)
  clock.hold('pointer')
  clock.release('pointer')
  vi.advanceTimersByTime(600_000)
  expect(ended).not.toHaveBeenCalled()
})
