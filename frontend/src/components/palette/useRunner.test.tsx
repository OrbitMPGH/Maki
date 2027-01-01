import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { expect, it, vi } from 'vitest'
import { useRunner, type Work } from './useRunner'

/** Runs something that answers with a link, and closes the window before it does when asked to. */
async function linkAfter(closes: boolean) {
  const go = vi.fn()
  const close = vi.fn()
  let work: Work = () => {}
  function Probe({ opened }: { opened: boolean }) {
    work = useRunner(opened, 1, close, go).work
    return null
  }
  const root = createRoot(document.createElement('div'))
  await act(async () => root.render(<Probe opened />))
  let answer: (link: { to: string }) => void = () => {}
  await act(async () => {
    work('read', () => new Promise<{ to: string }>((resolve) => (answer = resolve)))
  })
  if (closes) await act(async () => root.render(<Probe opened={false} />))
  await act(async () => answer({ to: '/read/5' }))
  await act(async () => root.unmount())
  return go.mock.calls
}

it('opens the link an action answers with, but not once the window is closed', async () => {
  expect(await linkAfter(false)).toEqual([[{ to: '/read/5' }]])
  expect(await linkAfter(true)).toEqual([])
})
