import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'

// Nothing to wait for: the row is where it is going at once.
vi.mock('../../lib/a11yPrefs', async (original) => ({
  ...(await original<typeof import('../../lib/a11yPrefs')>()),
  reduceMotion: () => true,
}))

import { SwipeRow } from './SwipeRow'

let host: HTMLElement
let root: Root
beforeEach(() => {
  host = document.body.appendChild(document.createElement('div'))
  root = createRoot(host)
  Object.defineProperty(HTMLElement.prototype, 'offsetWidth', { configurable: true, get: () => 300 })
  HTMLElement.prototype.setPointerCapture = () => {}
})
afterEach(async () => {
  await act(async () => root.unmount())
  host.remove()
  Reflect.deleteProperty(HTMLElement.prototype, 'offsetWidth')
})

/** A finger that takes the row well past where it goes. */
async function swipeAway(onSwipe: () => Promise<boolean>) {
  await act(async () =>
    root.render(
      <SwipeRow behind="Dismiss" onSwipe={onSwipe}>
        A notification
      </SwipeRow>,
    ),
  )
  const row = host.querySelector('.swipe-row')!
  const send = (type: string, clientX: number) =>
    act(async () => {
      const touch = { bubbles: true, pointerId: 1, pointerType: 'touch', isPrimary: true, clientX, clientY: 40 }
      row.dispatchEvent(new PointerEvent(type, touch))
    })
  await send('pointerdown', 700)
  for (const x of [680, 600, 450, 420]) await send('pointermove', x)
  await send('pointerup', 420)
  return { row, front: host.querySelector<HTMLElement>('.swipe-row-front')! }
}

it('keeps the row out of sight while it is being removed, and brings it back when that fails', async () => {
  let answer!: (left: boolean) => void
  const onSwipe = vi.fn(() => new Promise<boolean>((resolve) => (answer = resolve)))
  const { row, front } = await swipeAway(onSwipe)
  expect(onSwipe).toHaveBeenCalledTimes(1)
  expect(front.style.translate).toBe('-300px')

  await act(async () => answer(false))
  expect(front.style.translate).toBe('')
  expect(row.hasAttribute('data-swiping')).toBe(false)
})

it('leaves a removed row out of sight for the list to take out', async () => {
  const { front } = await swipeAway(async () => true)
  expect(front.style.translate).toBe('-300px')
})
