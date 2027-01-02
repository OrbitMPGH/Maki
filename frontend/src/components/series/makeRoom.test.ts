import { afterEach, expect, it, vi } from 'vitest'

let still = false
vi.mock('../../lib/a11yPrefs', async (original) => ({ ...(await original<object>()), reduceMotion: () => still }))

import { giveRoomBack, makeRoom } from './makeRoom'

const panel = () => {
  const el = document.body.appendChild(document.createElement('div'))
  el.style.height = '80px'
  return el
}
afterEach(() => {
  still = false
  document.body.replaceChildren()
})

it('moves nothing with reduced motion, and leaves at once', () => {
  still = true
  const el = panel()
  makeRoom(el)
  const leave = vi.fn(async () => {})
  giveRoomBack(el, leave)
  expect(el.getAnimations()).toHaveLength(0)
  expect(leave).toHaveBeenCalledTimes(1)
})

it('takes the room back before it leaves, and comes back when that fails', async () => {
  const el = panel()
  const leave = vi.fn().mockRejectedValue(new Error('offline'))
  giveRoomBack(el, leave)
  expect(leave).not.toHaveBeenCalled()
  el.getAnimations()[0].finish()
  await vi.waitFor(() => expect(leave).toHaveBeenCalledTimes(1))
  await vi.waitFor(() => expect(el.inert).toBe(false))
  expect(el.offsetHeight).toBe(80)
})
