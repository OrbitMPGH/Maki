import { act, lazy, useState, type ComponentType } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { MantineProvider } from '@mantine/core'
import { createAppTheme } from '../theme'
import { LazyOverlay, LazyWindow } from './LazyOverlay'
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

/** A window its page draws only while it is wanted, as most are. */
function Named({ window: Window }: { window: ComponentType<{ opened: boolean; onClose: () => void }> }) {
  const [name, setName] = useState<string | null>(null)
  return (
    <MantineProvider theme={theme}>
      <button onClick={() => setName('Salt')}>Rename</button>
      <output>{name}</output>
      <LazyWindow>{name !== null && <Window opened onClose={() => setName(null)} />}</LazyWindow>
    </MantineProvider>
  )
}

it('opens a window that is drawn open, and gives the focus back once it has gone', async () => {
  await act(async () => root.render(<Named window={({ opened, onClose }) => <Modal opened={opened} onClose={onClose} title="Rename">Name</Modal>} />))
  const opener = host.querySelector('button')!
  opener.focus()
  opener.click()
  await vi.waitFor(() => expect(document.querySelector('[role="dialog"]')?.contains(document.activeElement)).toBe(true))
  document.activeElement!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }))
  await vi.waitFor(() => expect(document.activeElement).toBe(opener))
  await vi.waitFor(() => expect(document.querySelector('.mantine-Modal-root')).toBeNull())
})

it('calls a window off with Escape while its code still loads', async () => {
  const Never = lazy(() => new Promise<{ default: ComponentType<{ opened: boolean; onClose: () => void }> }>(() => {}))
  await act(async () => root.render(<Named window={Never} />))
  await act(async () => host.querySelector('button')!.click())
  expect(host.querySelector('output')!.textContent).toBe('Salt')
  await act(async () => document.body.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true })))
  expect(host.querySelector('output')!.textContent).toBe('')
})

it('never draws a window that was called off before its code came', async () => {
  let arrive!: () => void
  const drawn = vi.fn()
  const Late = lazy(
    () =>
      new Promise<{ default: ComponentType<{ opened: boolean; onClose: () => void }> }>((resolve) => {
        arrive = () => resolve({ default: () => (drawn(), null) })
      }),
  )
  await act(async () => root.render(<Named window={Late} />))
  await act(async () => host.querySelector('button')!.click())
  await act(async () => document.body.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true })))
  await act(async () => arrive())
  expect(drawn).not.toHaveBeenCalled()
  await act(async () => host.querySelector('button')!.click())
  expect(drawn).toHaveBeenCalled()
})

it('leaves the window under it open when a window is called off', async () => {
  const closed = vi.fn()
  const Never = lazy(() => new Promise<{ default: ComponentType<{ opened: boolean; onClose: () => void }> }>(() => {}))
  await act(async () =>
    root.render(
      <MantineProvider theme={theme}>
        <Modal opened onClose={closed} title="Under">Name</Modal>
        <Named window={Never} />
      </MantineProvider>,
    ),
  )
  const escape = () => act(async () => document.body.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true })))
  await act(async () => host.querySelector('button')!.click())
  await escape()
  expect(host.querySelector('output')!.textContent).toBe('')
  expect(closed).not.toHaveBeenCalled()
  await escape()
  expect(closed).toHaveBeenCalledOnce()
})

it('calls off a window that is here but still waits before it shows', async () => {
  const Held = ({ onClose }: { opened: boolean; onClose: () => void }) => <Modal opened={false} onClose={onClose} title="Held">Name</Modal>
  await act(async () => root.render(<Named window={Held} />))
  await act(async () => host.querySelector('button')!.click())
  await act(() => new Promise((resolve) => setTimeout(resolve, 20)))
  await act(async () => document.body.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true })))
  expect(host.querySelector('output')!.textContent).toBe('')
})
