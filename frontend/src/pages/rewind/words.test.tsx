import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'

vi.mock('../../lib/a11yPrefs', async (original) => ({ ...(await original<object>()), reduceMotion: () => false }))

import { Swap } from './words'

let root: Root
let host: HTMLElement
const show = (id: string) => act(async () => root.render(<Swap id={id}>{id}</Swap>))
const words = () => host.querySelector('.rw-swap')!
const opacity = () => Number(getComputedStyle(words()).opacity)
/** Ends the fade out. */
const gone = () =>
  act(async () => {
    const [out] = words().getAnimations()
    const ended = new Promise((resolve) => out.addEventListener('finish', resolve))
    out.finish()
    await ended
  })

beforeEach(() => {
  host = document.body.appendChild(document.createElement('div'))
  root = createRoot(host)
})
afterEach(() => {
  act(() => root.unmount())
  host.remove()
})

it('fades the new words in, and goes from there when they change again', async () => {
  await show('one')
  await show('two')
  expect(words().textContent).toBe('one')
  await gone()
  expect(words().textContent).toBe('two')
  const coming = words().getAnimations()
  expect(coming).not.toHaveLength(0)
  expect(opacity()).toBeLessThan(0.5)

  // No flash: the second press starts from what was on screen.
  for (const animation of coming) animation.pause()
  const seen = opacity()
  await show('three')
  expect(opacity()).toBeLessThanOrEqual(seen)
  expect(words().getAnimations()).toHaveLength(1)
  await gone()
  expect(words().textContent).toBe('three')
  expect(words().getAnimations()).not.toHaveLength(0)
})
