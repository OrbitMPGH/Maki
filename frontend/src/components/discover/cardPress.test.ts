import type { MouseEvent, TouchEvent } from 'react'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { cardMenu, cardPress } from './cardPress'

const card = { providerId: '5', title: 'Salt', cover: null }
const press = cardPress(card)
const preventDefault = vi.fn()
const touch = (x: number, y: number, fingers = 1) =>
  ({ touches: Array.from({ length: fingers }, () => ({ clientX: x, clientY: y })), preventDefault }) as unknown as TouchEvent
const click = (x: number, y: number) => ({ clientX: x, clientY: y, preventDefault }) as unknown as MouseEvent

beforeEach(() => {
  vi.useFakeTimers()
  preventDefault.mockClear()
})
afterEach(() => {
  press.onTouchCancel()
  cardMenu.close()
  vi.useRealTimers()
})

it('opens on a long press, and the press opens nothing else', () => {
  press.onTouchStart(touch(40, 60))
  vi.advanceTimersByTime(499)
  expect(cardMenu.get()).toBeNull()
  vi.advanceTimersByTime(1)
  expect(cardMenu.get()).toEqual({ ...card, x: 40, y: 60 })
  press.onTouchEnd(touch(40, 60))
  expect(preventDefault).toHaveBeenCalledOnce()
})

it('leaves a tap to the card', () => {
  press.onTouchStart(touch(40, 60))
  press.onTouchEnd(touch(40, 60))
  vi.advanceTimersByTime(1000)
  expect(cardMenu.get()).toBeNull()
  expect(preventDefault).not.toHaveBeenCalled()
})

it('stays closed while the finger scrolls or a second one is down', () => {
  press.onTouchStart(touch(40, 60))
  press.onTouchMove(touch(40, 72))
  vi.advanceTimersByTime(1000)
  press.onTouchStart(touch(40, 60, 2))
  vi.advanceTimersByTime(1000)
  expect(cardMenu.get()).toBeNull()
})

it('holds through a finger that trembles', () => {
  press.onTouchStart(touch(40, 60))
  press.onTouchMove(touch(43, 64))
  vi.advanceTimersByTime(500)
  expect(cardMenu.get()).not.toBeNull()
})

it("opens once when the browser's own menu event comes with the long press", () => {
  const seen = vi.fn()
  const stop = cardMenu.subscribe(seen)
  press.onTouchStart(touch(40, 60))
  press.onContextMenu(click(41, 61))
  vi.advanceTimersByTime(1000)
  press.onContextMenu(click(41, 61))
  expect(seen).toHaveBeenCalledOnce()
  expect(preventDefault).toHaveBeenCalledTimes(2)
  stop()
})

it('opens on a right click, in place of the browser menu', () => {
  press.onContextMenu(click(12, 34))
  expect(cardMenu.get()).toEqual({ ...card, x: 12, y: 34 })
  expect(preventDefault).toHaveBeenCalledOnce()
})
