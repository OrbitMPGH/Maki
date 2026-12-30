import { act, useEffect, useRef } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { MantineProvider } from '@mantine/core'
import { createMemoryRouter, MemoryRouter, RouterProvider, useNavigate } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import { KeptPages, MAX_KEPT_PAGES } from './KeptPages'

function AnimatedDiscover() {
  return (
    <>
      <style>{':root { --dur-loop: 60s } @keyframes enter { from { opacity: 0 } }'}</style>
      <p id="entrance" style={{ animation: 'enter var(--dur-loop) backwards' }}>Discover</p>
      <p id="loader" style={{ animation: 'enter var(--dur-loop) infinite' }}>Loading</p>
    </>
  )
}

describe('KeptPages', () => {
  let host: HTMLElement
  let root: Root

  beforeEach(() => {
    ;(globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true
    host = document.createElement('div')
    document.body.append(host)
    root = createRoot(host)
  })

  afterEach(async () => {
    await act(async () => root.unmount())
    host.remove()
  })

  it('shows a page that comes back without its entrances', async () => {
    host.className = 'mantine-AppShell-main'
    const router = createMemoryRouter(
      [{ path: '*', element: <KeptPages homeEnabled={false} Discover={AnimatedDiscover} /> }],
      { initialEntries: ['/discover'] },
    )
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
  })

  it('caps kept pages at 1 to bound hidden DOM while preserving 1-hop back navigation', async () => {
    expect(MAX_KEPT_PAGES).toBe(1)

    const mounts = { home: 0, library: 0, discover: 0 }
    const unmounts = { home: 0, library: 0, discover: 0 }
    let go: ((path: string) => void) | null = null

    function makePage(key: keyof typeof mounts) {
      return function Page() {
        const mounted = useRef(false)
        useEffect(() => {
          if (!mounted.current) {
            mounted.current = true
            mounts[key]++
          }
          return () => {
            unmounts[key]++
          }
        }, [])
        return <div data-page={key}>{key}</div>
      }
    }

    const Home = makePage('home')
    const Library = makePage('library')
    const Discover = makePage('discover')

    function Navigator() {
      const navigate = useNavigate()
      go = (path: string) => navigate(path)
      return null
    }

    await act(async () => {
      root.render(
        <MantineProvider>
          <MemoryRouter initialEntries={['/home']}>
            <Navigator />
            <KeptPages homeEnabled Home={Home} Library={Library} Discover={Discover} />
          </MemoryRouter>
        </MantineProvider>,
      )
    })

    expect(document.querySelector('[data-kept-portal="home"]')).not.toBeNull()
    expect(mounts.home).toBe(1)

    // Moving to a non-kept route (/settings) keeps the 1 most recent kept page (/home) mounted.
    await act(async () => go!('/settings'))
    const homePortal = document.querySelector<HTMLElement>('[data-kept-portal="home"]')
    expect(homePortal).not.toBeNull()
    expect(homePortal?.style.display).toBe('none')
    expect(host.querySelector('[data-page="home"]')).not.toBeNull()

    // Moving to another kept route (/library) evicts /home so at most 1 kept page stays mounted.
    await act(async () => go!('/library'))
    expect(document.querySelector('[data-kept-portal="home"]')).toBeNull()
    expect(document.querySelector('[data-kept-portal="library"]')).not.toBeNull()
    expect(host.querySelector('[data-page="home"]')).toBeNull()
    expect(host.querySelector('[data-page="library"]')).not.toBeNull()
    expect(unmounts.home).toBeGreaterThanOrEqual(1)
  })
})
