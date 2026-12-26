import { act, useState } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { MantineProvider } from '@mantine/core'
import { createAppTheme } from '../theme'
import { LazyOverlay } from './LazyOverlay'
import { Modal } from './ui/Modal'

// The unit browser asks for reduced motion, which the theme passes on to Mantine.
const theme = createAppTheme()

let root: Root
let host: HTMLElement

function Page() {
  const [open, setOpen] = useState(false)
  return (
    <MantineProvider theme={theme}>
      <button onClick={() => setOpen(true)}>Open</button>
      <LazyOverlay open={open}>
        {(committed, onExited) => (
          <Modal
            opened={committed && open}
            onClose={() => setOpen(false)}
            onExitTransitionEnd={onExited}
            title="Window"
          >
            <button onClick={() => setOpen(false)}>Done</button>
          </Modal>
        )}
      </LazyOverlay>
    </MantineProvider>
  )
}

beforeEach(async () => {
  host = document.createElement('div')
  document.body.append(host)
  root = createRoot(host)
  await act(async () => root.render(<Page />))
})

afterEach(async () => {
  await act(async () => root.unmount())
  host.remove()
})

it('gives the focus back with motion off, then unmounts the window', async () => {
  const opener = host.querySelector('button')!
  opener.focus()
  opener.click()
  const done = await vi.waitFor(() => {
    const button = [...document.querySelectorAll('button')].find((b) => b.textContent === 'Done')
    expect(button).toBeDefined()
    return button!
  })
  done.focus()
  done.click()
  await vi.waitFor(() => expect(document.activeElement).toBe(opener))
  await vi.waitFor(() => expect(document.querySelector('.mantine-Modal-root')).toBeNull())
})
