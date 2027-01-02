import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { MemoryRouter } from 'react-router-dom'
import { I18nProvider } from '@lingui/react'
import { MantineProvider } from '@mantine/core'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { SeriesDto } from '../../api/types'
import { i18n } from '../../i18n'
import { createAppTheme } from '../../theme'

const inlineControl = vi.hoisted(() => ({
  failCount: 0,
  attempts: 0,
}))

vi.mock('../../lib/retryableLazy', async (importOriginal) => {
  const real = await importOriginal<typeof import('../../lib/retryableLazy')>()
  return {
    ...real,
    retryableLazy: ((load: () => Promise<{ default: never }>) => {
      if (!load.toString().includes('SeriesInlineWindows')) return real.retryableLazy(load)
      return real.retryableLazy(() => {
        inlineControl.attempts += 1
        if (inlineControl.failCount > 0) {
          inlineControl.failCount -= 1
          return Promise.reject(new Error('Inline windows chunk failed'))
        }
        return load()
      })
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

import { SeriesWindows } from './SeriesWindows'
import { useSeriesWindows, type SeriesWindowsState } from './useSeriesWindows'
import type { SeriesActions } from './useSeriesActions'
import type { SeriesPage } from './useSeriesPage'

const theme = createAppTheme()

const baseSeries = {
  id: 42,
  title: 'Yotsuba&!',
  displayTitle: 'Yotsuba&!',
  originalTitle: null,
  altTitles: [],
  coverUrl: null,
  rootFolderId: 1,
  ratingBreakdown: null,
  provisionalRating: null,
} as unknown as SeriesDto

const basePage = {
  chapters: [],
  readStateFor: () => null,
  missingWanted: 3,
  canDownload: true,
  pendingProposal: null,
  seriesId: 42,
  rootFolders: [],
  offlineSaved: 2,
  offlineBytes: 4096,
  canEditMetadata: true,
  can: () => true,
  canDelete: true,
  hasGroupSource: false,
  conversionHistory: null,
} as unknown as SeriesPage

const baseActions = {
  searchMissing: { isPending: false },
  queueAllWanted: vi.fn(),
  queueNext: vi.fn(),
  downloadNext: { isPending: false },
  restoreSeries: { isPending: false },
  restoreArchived: vi.fn(),
  refresh: { mutate: vi.fn() },
} as unknown as SeriesActions

let latestWindows: SeriesWindowsState
let root: Root
let host: HTMLElement

function Harness() {
  const windows = useSeriesWindows()
  latestWindows = windows
  return (
    <QueryClientProvider client={new QueryClient()}>
      <I18nProvider i18n={i18n}>
        <MantineProvider theme={theme}>
          <MemoryRouter>
            <button type="button" onClick={() => windows.open('downloadAll')}>
              Open download all
            </button>
            <SeriesWindows page={basePage} series={baseSeries} windows={windows} actions={baseActions} />
          </MemoryRouter>
        </MantineProvider>
      </I18nProvider>
    </QueryClientProvider>
  )
}

describe('SeriesWindows inline modal recovery', () => {
  let consoleErrorSpy: ReturnType<typeof vi.spyOn>

  beforeEach(async () => {
    inlineControl.failCount = 0
    inlineControl.attempts = 0
    toastSpy.show.mockClear()
    consoleErrorSpy = vi.spyOn(console, 'error').mockImplementation(() => {})
    i18n.loadAndActivate({ locale: 'en', messages: {} })
    host = document.body.appendChild(document.createElement('div'))
    root = createRoot(host)
    await act(async () => root.render(<Harness />))
  })

  afterEach(async () => {
    await act(async () => root.unmount())
    host.remove()
    consoleErrorSpy.mockRestore()
  })

  it('closes the open inline window, notifies on chunk load failure, and succeeds on retry', async () => {
    inlineControl.failCount = 1

    const button = host.querySelector('button')!
    await act(async () => button.click())

    await vi.waitFor(() => {
      expect(toastSpy.show).toHaveBeenCalledWith(
        expect.objectContaining({
          color: 'var(--danger)',
          message: expect.stringContaining("didn't load"),
        }),
      )
    })
    expect(latestWindows.isOpen('downloadAll')).toBe(false)
    expect(inlineControl.attempts).toBe(1)

    // Retry opening the same inline modal now that the chunk can load.
    await act(async () => button.click())
    await vi.waitFor(() => {
      expect(document.body.textContent).toContain('Download 3 wanted chapters?')
    })
    expect(latestWindows.isOpen('downloadAll')).toBe(true)
    expect(inlineControl.attempts).toBe(2)
  })
})
