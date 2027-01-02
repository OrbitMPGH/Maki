import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { I18nProvider } from '@lingui/react'
import { MantineProvider } from '@mantine/core'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { i18n } from '../../i18n'

const panelControl = vi.hoisted(() => ({
  failCount: 0,
  deferred: null as null | { promise: Promise<void>; resolve: () => void },
  loads: 0,
  preloads: 0,
  reset: () => {},
}))

vi.mock('../../lib/retryableLazy', async (importOriginal) => {
  const real = await importOriginal<typeof import('../../lib/retryableLazy')>()
  return {
    ...real,
    retryableLazy: ((load: () => Promise<{ default: never }>) => {
      if (!load.toString().includes('RatingPanel')) return real.retryableLazy(load)
      const make = () =>
        real.retryableLazy(async () => {
          panelControl.loads += 1
          if (panelControl.deferred) await panelControl.deferred.promise
          if (panelControl.failCount > 0) {
            panelControl.failCount -= 1
            throw new Error('Rating panel chunk failed')
          }
          return load()
        })
      let current = make()
      panelControl.reset = () => {
        current = make()
      }
      function Proxy(props: never) {
        return current(props)
      }
      Proxy.reset = () => current.reset()
      Proxy.preload = () => {
        panelControl.preloads += 1
        current.preload()
      }
      Proxy.load = () => current.load()
      return Proxy
    }) as unknown as typeof real.retryableLazy,
  }
})

const toastSpy = vi.hoisted(() => ({
  show: vi.fn(),
}))

vi.mock('../../lib/toast', async (importOriginal) => {
  const real = await importOriginal<typeof import('../../lib/toast')>()
  return {
    ...real,
    notifications: {
      ...real.notifications,
      show: toastSpy.show,
    },
  }
})

import { RatingPanelOpener } from './RatingPanelOpener'

let root: Root
let host: HTMLElement

function makeDeferred() {
  let resolve!: () => void
  const promise = new Promise<void>((r) => {
    resolve = r
  })
  return { promise, resolve }
}

function renderOpener() {
  return act(async () =>
    root.render(
      <QueryClientProvider client={new QueryClient()}>
        <I18nProvider i18n={i18n}>
          {/* Default MantineProvider keeps Popover transition non-zero so closing animation behavior is exercised. */}
          <MantineProvider>
            <RatingPanelOpener
              panel={{
                seriesId: 1,
                value: 7,
                finished: false,
                breakdown: undefined,
                onChange: vi.fn(),
              }}
              target={(toggle, opened) => (
                <button type="button" aria-expanded={opened} onClick={toggle}>
                  Rate
                </button>
              )}
            />
          </MantineProvider>
        </I18nProvider>
      </QueryClientProvider>,
    ),
  )
}

describe('RatingPanelOpener lazy loading', () => {
  let consoleErrorSpy: ReturnType<typeof vi.spyOn>

  beforeEach(async () => {
    vi.stubGlobal('fetch', () => new Promise(() => {}))
    panelControl.reset()
    panelControl.failCount = 0
    panelControl.deferred = null
    panelControl.loads = 0
    panelControl.preloads = 0
    toastSpy.show.mockClear()
    consoleErrorSpy = vi.spyOn(console, 'error').mockImplementation(() => {})
    i18n.loadAndActivate({ locale: 'en', messages: {} })
    host = document.body.appendChild(document.createElement('div'))
    root = createRoot(host)
    await renderOpener()
  })

  afterEach(async () => {
    await act(async () => root.unmount())
    host.remove()
    vi.unstubAllGlobals()
    consoleErrorSpy.mockRestore()
  })

  it('preloads on hover and focus, cancels pending open on Escape, and keeps panel mounted during exit animation', async () => {
    const trigger = host.querySelector<HTMLButtonElement>('button')!

    // Hover and focus trigger preload.
    panelControl.deferred = makeDeferred()
    await act(async () => {
      trigger.dispatchEvent(new PointerEvent('pointerover', { bubbles: true }))
    })
    expect(panelControl.preloads).toBeGreaterThanOrEqual(1)
    const afterHover = panelControl.preloads
    await act(async () => {
      trigger.focus()
    })
    expect(panelControl.preloads).toBeGreaterThan(afterHover)

    // Clicking while chunk is still pending does not open an empty dropdown; Escape cancels it.
    await act(async () => trigger.click())
    expect(document.querySelector('.mantine-Popover-dropdown')).toBeNull()
    await act(async () => {
      trigger.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }))
    })
    const gate = panelControl.deferred
    panelControl.deferred = null
    await act(async () => {
      gate.resolve()
      await Promise.resolve()
    })
    expect(document.querySelector('.mantine-Popover-dropdown')).toBeNull()

    // Now open with chunk loaded: focus traps inside dropdown and panel renders.
    await act(async () => {
      trigger.focus()
      trigger.click()
    })
    const dropdown = await vi.waitFor(() => {
      const el = document.querySelector<HTMLElement>('.mantine-Popover-dropdown')
      expect(el).not.toBeNull()
      expect(el!.querySelector('.rating-panel')).not.toBeNull()
      return el!
    })
    await vi.waitFor(() => expect(dropdown.contains(document.activeElement)).toBe(true))

    // Press Escape to close: panel content stays inside dropdown during the exit transition rather than collapsing empty.
    await act(async () => {
      document.activeElement!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }))
    })
    const exitingDropdown = document.querySelector('.mantine-Popover-dropdown')
    if (exitingDropdown) {
      expect(exitingDropdown.querySelector('.rating-panel')).not.toBeNull()
    }
    await vi.waitFor(() => expect(document.querySelector('.mantine-Popover-dropdown')).toBeNull())
    await vi.waitFor(() => expect(document.activeElement).toBe(trigger))
  })

  it('shows a load failure toast and succeeds on retry', async () => {
    // A pointer an earlier file left over the button preloads the panel as it appears, so start again unloaded.
    panelControl.reset()
    panelControl.failCount = 99
    const trigger = host.querySelector<HTMLButtonElement>('button')!
    await act(async () => trigger.click())

    await vi.waitFor(() => {
      expect(toastSpy.show).toHaveBeenCalledWith(
        expect.objectContaining({
          color: 'var(--danger)',
          message: expect.stringContaining("didn't load"),
        }),
      )
    })
    await vi.waitFor(() => expect(document.querySelector('.mantine-Popover-dropdown')).toBeNull())

    // Retry succeeds and opens the rating panel.
    panelControl.failCount = 0
    await act(async () => trigger.click())
    await vi.waitFor(() => {
      expect(document.querySelector('.mantine-Popover-dropdown .rating-panel')).not.toBeNull()
    })
  })
})
