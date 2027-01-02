import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { expect, it, vi } from 'vitest'
import { useNotesEscape } from './useNotesEscape'

function Notes({ close }: { close: () => void }) {
  useNotesEscape(true, close)
  return null
}

it('leaves Escape to the settings while they stand over the notes', async () => {
  const close = vi.fn()
  const root = createRoot(document.createElement('div'))
  await act(async () => root.render(<Notes close={close} />))
  const escape = () => {
    const event = new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true })
    document.body.dispatchEvent(event)
    return event.defaultPrevented
  }
  const settings = document.body.appendChild(document.createElement('div'))
  settings.className = 'reader-settings'
  expect(escape()).toBe(false)
  expect(close).not.toHaveBeenCalled()
  settings.remove()
  expect(escape()).toBe(true)
  expect(close).toHaveBeenCalledTimes(1)
  await act(async () => root.unmount())
})
