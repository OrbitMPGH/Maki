import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { expect, it, vi } from 'vitest'
// Ahead of the router's listener, as in the app (main.tsx).
import { useLeaveGuard } from './useLeaveGuard'
import { UNSAFE_createBrowserHistory, unstable_HistoryRouter as HistoryRouter, useLocation } from 'react-router-dom'

const settle = () => act(async () => new Promise((resolve) => setTimeout(resolve, 100)))

it("asks on the browser's Back before the page is left, and goes on once it may", async () => {
  const startedAt = window.location.href
  const history = UNSAFE_createBrowserHistory({ v5Compat: true })
  history.push('/library')
  history.push('/settings')
  const drawn = vi.fn()
  let proceed: (() => void) | undefined
  function Settings() {
    const { pathname } = useLocation()
    drawn(pathname)
    useLeaveGuard(
      (target) => target.pathname !== '/settings',
      (go) => (proceed = go),
    )
    return null
  }
  const root = createRoot(document.createElement('div'))
  await act(async () =>
    root.render(
      <HistoryRouter history={history}>
        <Settings />
      </HistoryRouter>,
    ),
  )
  await act(async () => window.history.back())
  await settle()
  expect(proceed).toBeDefined()
  expect(window.location.pathname).toBe('/settings')
  expect(drawn).not.toHaveBeenCalledWith('/library')

  await act(async () => proceed!())
  await settle()
  expect(window.location.pathname).toBe('/library')
  expect(drawn).toHaveBeenLastCalledWith('/library')
  await act(async () => root.unmount())
  window.history.replaceState(null, '', startedAt)
})
