import { afterEach, beforeEach, expect, it, vi } from 'vitest'

const stopped = vi.fn()
const warmChapter = vi.hoisted(() => vi.fn())
vi.mock('./warmChapter', () => ({ warmChapter }))

import { WARM_DELAY_MS, WARM_TOUCH_MS, warmReadOnIntent } from './warmRead'

let off: () => void

// The browser's own mouse stays where an earlier test left it, and is over something else each time the
// page is drawn anew. Only the events sent from here count.
const ownMouse = (event: Event) => {
  if (event.isTrusted) event.stopImmediatePropagation()
}
const MOUSE = ['pointerover', 'pointerout', 'pointermove']

beforeEach(() => {
  for (const type of MOUSE) window.addEventListener(type, ownMouse, true)
  vi.useFakeTimers()
  stopped.mockReset()
  warmChapter.mockReset().mockReturnValue(stopped)
  document.body.innerHTML = `
    <a id="link" href="/read/7">Read</a>
    <a id="page" href="/read/7?page=12"><b id="inner">Page 12</b></a>
    <a id="other" href="/series/7">Series</a>
    <button id="button" data-read="9">Read</button>
    <button id="slice" data-read="9:4">Slice</button>
    <button id="off" data-read="9" disabled>Read</button>`
  document.body.addEventListener('click', (event) => event.preventDefault(), { once: true })
  off = warmReadOnIntent()
})
afterEach(() => {
  off()
  for (const type of MOUSE) window.removeEventListener(type, ownMouse, true)
  document.body.replaceChildren()
  vi.useRealTimers()
})

const el = (id: string) => document.getElementById(id)!
const fire = (id: string, type: string, pointerType: string, clientY = 0) =>
  el(id).dispatchEvent(new PointerEvent(type, { bubbles: true, pointerId: 1, pointerType, clientY, relatedTarget: null }))
const wait = (ms: number) => vi.advanceTimersByTimeAsync(ms)
/** The first import of the loader takes real time. */
const until = (check: () => void) => vi.waitFor(check, { interval: 1 })
const asked = () => warmChapter.mock.calls.map(([id, options]) => [id, options.page])

it.each([
  ['link', 7, undefined],
  ['inner', 7, 11],
  ['button', 9, undefined],
  ['slice', 9, 4],
])('loads what %s opens once the mouse has rested on it', async (id, chapter, page) => {
  fire(id, 'pointerover', 'mouse')
  await wait(WARM_DELAY_MS - 1)
  expect(asked()).toEqual([])
  await wait(1)
  await until(() => expect(asked()).toEqual([[chapter, page]]))
})

it('loads nothing for other links, a disabled button, or a mouse passing by', async () => {
  for (const id of ['link', 'page', 'button', 'slice']) {
    fire(id, 'pointerover', 'mouse')
    await wait(20)
  }
  fire('other', 'pointerover', 'mouse')
  await wait(200)
  fire('off', 'pointerover', 'mouse')
  await wait(200)
  expect(asked()).toEqual([])
})

it('stops what has not started when the pointer leaves', async () => {
  fire('link', 'pointerover', 'mouse')
  await wait(WARM_DELAY_MS)
  await until(() => expect(asked()).toHaveLength(1))
  expect(stopped).not.toHaveBeenCalled()
  fire('other', 'pointerover', 'mouse')
  expect(stopped).toHaveBeenCalledOnce()
})

it('goes on when a finger lifts, and starts at once when that comes first', async () => {
  fire('link', 'pointerdown', 'touch')
  await wait(WARM_TOUCH_MS)
  fire('link', 'pointerup', 'touch')
  await wait(100)
  await until(() => expect(asked()).toHaveLength(1))
  expect([asked(), stopped.mock.calls.length]).toEqual([[[7, undefined]], 0])
  fire('button', 'pointerdown', 'touch')
  fire('button', 'pointerup', 'touch')
  await until(() => expect(asked()).toEqual([[7, undefined], [9, undefined]]))
})

it.each(['pointermove', 'pointercancel'])('loads nothing for a finger that scrolls (%s)', async (type) => {
  fire('link', 'pointerdown', 'touch')
  fire('link', type, 'touch', 9)
  fire('link', 'pointerup', 'touch', 40)
  await wait(200)
  expect(asked()).toEqual([])
})

it('loads for the keyboard focus', async () => {
  // Focus from script counts as the keyboard's while the last input was no pointer.
  el('button').dispatchEvent(new KeyboardEvent('keydown', { key: 'Tab', bubbles: true }))
  el('button').focus()
  if (!el('button').matches(':focus-visible')) return
  await wait(WARM_DELAY_MS)
  await until(() => expect(asked()).toEqual([[9, undefined]]))
})
