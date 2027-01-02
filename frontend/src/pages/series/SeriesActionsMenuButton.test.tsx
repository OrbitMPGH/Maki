import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { I18nProvider } from '@lingui/react'
import { MantineProvider } from '@mantine/core'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { i18n } from '../../i18n'
import { createAppTheme } from '../../theme'

const menuControl = vi.hoisted(() => ({
  failCount: 0,
  deferred: null as null | { promise: Promise<void>; resolve: () => void },
  loads: 0,
  reset: () => {},
}))

vi.mock('../../lib/retryableLazy', async (importOriginal) => {
  const real = await importOriginal<typeof import('../../lib/retryableLazy')>()
  return {
    ...real,
    retryableLazy: ((load: () => Promise<{ default: never }>) => {
      if (!load.toString().includes('SeriesActionsMenu')) return real.retryableLazy(load)
      const make = () =>
        real.retryableLazy(async () => {
          menuControl.loads += 1
          if (menuControl.deferred) await menuControl.deferred.promise
          if (menuControl.failCount > 0) {
            menuControl.failCount -= 1
            throw new Error('Actions menu chunk failed')
          }
          return load()
        })
      let current = make()
      menuControl.reset = () => {
        current = make()
      }
      function Proxy(props: never) {
        return current(props)
      }
      Proxy.reset = () => current.reset()
      Proxy.preload = () => current.preload()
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

import type { SeriesActionsMenuProps } from '../../components/series/SeriesActionsMenu'
import { SeriesActionsMenuButton } from './SeriesHeader'

const theme = createAppTheme()

const baseProps: SeriesActionsMenuProps = {
  title: 'Yotsuba&!',
  monitorMode: 'All',
  incognito: 'Off',
  notificationMode: 'Default',
  upgradeProfileId: null,
  upgradeProfiles: [],
  readFileCleanup: 'Default',
  readFileCleanupActive: false,
  pageConversion: 'Default',
  canSetPageConversion: true,
  canEdit: true,
  canCleanUpReadFiles: true,
  canScanUpgrades: true,
  scanningUpgrades: false,
  searchingVolumes: false,
  canArchive: true,
  archived: false,
  canRemove: true,
  onRefreshChapters: vi.fn(),
  onRefreshMetadata: vi.fn(),
  onEditMetadata: vi.fn(),
  onRescan: vi.fn(),
  onMove: vi.fn(),
  onRename: vi.fn(),
  onSetMonitor: vi.fn(),
  onSetIncognito: vi.fn(),
  onSetNotify: vi.fn(),
  onSetUpgradeProfile: vi.fn(),
  onSetReadFileCleanup: vi.fn(),
  onSetPageConversion: vi.fn(),
  onScanUpgrades: vi.fn(),
  onSearchVolumes: vi.fn(),
  onArchive: vi.fn(),
  onRestore: vi.fn(),
  onRemove: vi.fn(),
}

let root: Root
let host: HTMLElement

function makeDeferred() {
  let resolve!: () => void
  const promise = new Promise<void>((r) => {
    resolve = r
  })
  return { promise, resolve }
}

describe('SeriesActionsMenuButton lazy dropdown', () => {
  let consoleErrorSpy: ReturnType<typeof vi.spyOn>

  beforeEach(async () => {
    menuControl.reset()
    menuControl.failCount = 0
    menuControl.deferred = null
    menuControl.loads = 0
    toastSpy.show.mockClear()
    consoleErrorSpy = vi.spyOn(console, 'error').mockImplementation(() => {})
    i18n.loadAndActivate({ locale: 'en', messages: {} })
    host = document.body.appendChild(document.createElement('div'))
    root = createRoot(host)
    await act(async () =>
      root.render(
        <I18nProvider i18n={i18n}>
          <MantineProvider theme={theme}>
            <SeriesActionsMenuButton {...baseProps} />
          </MantineProvider>
        </I18nProvider>,
      ),
    )
  })

  afterEach(async () => {
    await act(async () => root.unmount())
    host.remove()
    consoleErrorSpy.mockRestore()
  })

  it('keeps menu ARIA on the trigger, supports cancelling pending open, and returns focus on Escape', async () => {
    const trigger = host.querySelector<HTMLButtonElement>('button')!
    expect(trigger.getAttribute('aria-haspopup')).toBe('menu')
    expect(trigger.getAttribute('aria-expanded')).toBe('false')

    // Hold the first load pending and cancel it with Escape on the trigger.
    const gate = makeDeferred()
    menuControl.deferred = gate
    await act(async () => {
      trigger.focus()
      trigger.click()
    })
    expect(document.querySelector('[role="menu"]')).toBeNull()
    await act(async () => {
      trigger.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }))
    })
    menuControl.deferred = null
    await act(async () => {
      gate.resolve()
      await Promise.resolve()
    })
    // Resolving after Escape must not pop the menu open.
    expect(document.querySelector('[role="menu"]')).toBeNull()
    expect(trigger.getAttribute('aria-expanded')).toBe('false')

    // First real open: moves focus into the menu, ArrowDown focuses an item, Escape returns focus to trigger.
    await act(async () => {
      trigger.focus()
      trigger.click()
    })
    const menu = await vi.waitFor(() => {
      const el = document.querySelector<HTMLElement>('[role="menu"]')
      expect(el).not.toBeNull()
      return el!
    })
    expect(trigger.getAttribute('aria-expanded')).toBe('true')
    await vi.waitFor(() => expect(menu.contains(document.activeElement)).toBe(true))

    await act(async () => {
      document.activeElement!.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowDown', bubbles: true, cancelable: true }))
    })
    await vi.waitFor(() => expect(document.activeElement?.getAttribute('role')).toBe('menuitem'))

    await act(async () => {
      document.activeElement!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }))
    })
    await vi.waitFor(() => expect(document.querySelector('[role="menu"]')).toBeNull())
    await vi.waitFor(() => expect(document.activeElement).toBe(trigger))
    expect(trigger.getAttribute('aria-expanded')).toBe('false')
  })

  it('shows a load failure toast and recovers on retry', async () => {
    menuControl.failCount = 99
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
    expect(document.querySelector('[role="menu"]')).toBeNull()

    // Retry succeeds and opens the menu once the chunk is reachable again.
    menuControl.failCount = 0
    await act(async () => trigger.click())
    await vi.waitFor(() => expect(document.querySelector('[role="menu"]')).not.toBeNull())
  })
})
