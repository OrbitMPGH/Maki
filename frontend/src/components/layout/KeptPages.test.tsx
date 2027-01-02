import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { MantineProvider } from '@mantine/core'
import { createMemoryRouter, RouterProvider } from 'react-router-dom'
import { expect, it } from 'vitest'
import { KeptPages } from './KeptPages'

function Discover() {
  return (
    <>
      <style>{':root { --dur-loop: 60s } @keyframes enter { from { opacity: 0 } }'}</style>
      <p id="entrance" style={{ animation: 'enter var(--dur-loop) backwards' }}>Discover</p>
      <p id="loader" style={{ animation: 'enter var(--dur-loop) infinite' }}>Loading</p>
    </>
  )
}

it('shows a page that comes back without its entrances', async () => {
  const host = document.body.appendChild(document.createElement('div'))
  host.className = 'mantine-AppShell-main'
  const router = createMemoryRouter(
    [{ path: '*', element: <KeptPages homeEnabled={false} Discover={Discover} /> }],
    { initialEntries: ['/discover'] },
  )
  const root = createRoot(host)
  await act(async () =>
    root.render(
      <MantineProvider>
        <RouterProvider router={router} />
      </MantineProvider>,
    ),
  )
  const plays = (id: string) =>
    document.getElementById(id)!.getAnimations().some((run) => run.playState === 'running')
  expect(plays('entrance')).toBe(true)
  await act(async () => router.navigate('/series/1'))
  await act(async () => router.navigate('/discover'))
  expect(plays('entrance')).toBe(false)
  expect(plays('loader')).toBe(true)
  await act(async () => root.unmount())
  host.remove()
})
