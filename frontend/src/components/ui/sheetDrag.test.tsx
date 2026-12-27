import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'

// Nothing to wait for: a sheet that goes back is there at once.
vi.mock('../../lib/a11yPrefs', async (original) => ({
  ...(await original<typeof import('../../lib/a11yPrefs')>()),
  reduceMotion: () => true,
}))

import { attachSheetDrag, sheetGoesThrough, sheetIntent } from './sheetDrag'

const HEIGHT = 500
let host: HTMLElement
let root: Root
let detach: () => void
let answer: boolean
let open: boolean
const onClose = vi.fn(() => {
  open = !answer
  return answer
})

beforeEach(async () => {
  answer = true
  open = true
  onClose.mockClear()
  host = document.body.appendChild(document.createElement('div'))
  root = createRoot(host)
  await act(async () =>
    root.render(
      <div className="sheet" style={{ height: HEIGHT }}>
        <div className="sheet-grip" style={{ height: 20 }} />
        <div className="list" style={{ height: 200, overflowY: 'auto' }}>
          <div className="row" style={{ height: 900 }}>
            <input type="text" />
            <div className="own" data-no-drag="" />
          </div>
        </div>
      </div>,
    ),
  )
  detach = attachSheetDrag(host, { parts: () => ({ sheet: sheet(), dim: null }), onClose, isOpen: () => open })
})
afterEach(async () => {
  detach()
  await act(async () => root.unmount())
  host.remove()
})

const find = (selector: string) => host.querySelector<HTMLElement>(selector)!
const sheet = () => find('.sheet')

/** A finger from one point through others. `ms` is how long each step takes. */
function drag(from: HTMLElement, steps: [x: number, y: number][], ms = 400, pointerType = 'touch') {
  let at = 1000
  const send = (type: string, [x, y]: [number, number]) => {
    const event = new PointerEvent(type, { bubbles: true, pointerId: 1, pointerType, isPrimary: true, clientX: 100 + x, clientY: 100 + y })
    Object.defineProperty(event, 'timeStamp', { value: at })
    at += ms
    from.dispatchEvent(event)
  }
  send('pointerdown', [0, 0])
  for (const step of steps) send('pointermove', step)
  at -= ms
  send('pointerup', steps[steps.length - 1])
}
const through = (share: number) => HEIGHT * share + 10

it('closes from 41% and goes back from 39%', () => {
  drag(find('.sheet-grip'), [[0, 40], [0, through(0.39)]])
  expect(onClose).not.toHaveBeenCalled()
  expect(sheet().style.translate).toBe('')

  drag(find('.sheet-grip'), [[0, 40], [0, through(0.41)]])
  expect(onClose).toHaveBeenCalledTimes(1)
})

it('closes on a flick, however short', () => {
  drag(find('.sheet-grip'), [[0, 12], [0, 40], [0, 70]], 20)
  expect(onClose).toHaveBeenCalledTimes(1)
  expect(sheetGoesThrough(23, HEIGHT, 2)).toBe(false)
  expect(sheetGoesThrough(24, HEIGHT, 0.5)).toBe(true)
})

it('lets a scrolled list scroll, and comes along once the list is at its top', () => {
  find('.list').scrollTop = 50
  drag(find('.row'), [[0, 40], [0, 400]])
  expect(onClose).not.toHaveBeenCalled()
  find('.list').scrollTop = 0
  drag(find('.row'), [[0, 40], [0, 400]])
  expect(onClose).toHaveBeenCalledTimes(1)
})

it('leaves a move to the side, a push up in the list, a text field and a marked part alone', () => {
  drag(find('.sheet-grip'), [[40, 12], [200, 400]])
  drag(find('.row'), [[0, -40], [0, 400]])
  drag(find('input'), [[0, 40], [0, 400]])
  drag(find('.own'), [[0, 40], [0, 400]])
  drag(find('.sheet-grip'), [[0, 40], [0, 400]], 400, 'mouse')
  expect(onClose).not.toHaveBeenCalled()
  expect(sheet().style.translate).toBe('')
  expect(sheetIntent(3, 5, true)).toBe('wait')
})

it('goes back when the window asks first', () => {
  answer = false
  drag(find('.sheet-grip'), [[0, 40], [0, 400]])
  expect(onClose).toHaveBeenCalledTimes(1)
  expect(sheet().style.translate).toBe('')
  expect(sheet().hasAttribute('data-dragging')).toBe(false)
})

it('gives a little when it is pulled up, and no more', () => {
  const grip = find('.sheet-grip')
  const send = (type: string, clientY: number) =>
    grip.dispatchEvent(new PointerEvent(type, { bubbles: true, pointerId: 1, pointerType: 'touch', isPrimary: true, clientX: 100, clientY }))
  send('pointerdown', 400)
  send('pointermove', 100)
  expect(sheet().style.translate).toBe('0px -8px')
  send('pointerup', 100)
  expect(sheet().style.translate).toBe('')
})
