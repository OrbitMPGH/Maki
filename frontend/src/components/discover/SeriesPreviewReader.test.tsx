import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { i18n } from '@lingui/core'
import { I18nProvider } from '@lingui/react'
import { MantineProvider } from '@mantine/core'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'

vi.mock('../../api/preview', async (original) => ({
  ...(await original<object>()),
  holdSeriesPreview: () => () => {},
  useSeriesPreview: () => ({ data: undefined, error: null }),
}))

import { SeriesPreviewReader } from './SeriesPreviewReader'
import type { AddToLibrary } from './useAddToLibrary'

const onClose = vi.fn()
let root: Root
let host: HTMLElement
const settle = () => act(async () => new Promise((resolve) => setTimeout(resolve, 60)))

beforeEach(async () => {
  i18n.loadAndActivate({ locale: 'en', messages: {} })
  onClose.mockClear()
  host = document.body.appendChild(document.createElement('div'))
  root = createRoot(host)
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, enabled: false } } })
  await act(async () =>
    root.render(
      <QueryClientProvider client={client}>
        <I18nProvider i18n={i18n}>
          <MantineProvider>
            <input aria-label="Search" />
            <SeriesPreviewReader
              providerId="1" title="Salt" coverUrl={null} seriesType={null} onClose={onClose}
              add={{} as AddToLibrary} shortlistSource={null} onLeave={vi.fn()}
            />
          </MantineProvider>
        </I18nProvider>
      </QueryClientProvider>,
    ),
  )
  await settle()
})
afterEach(async () => {
  await act(async () => root.unmount())
  await settle()
  host.remove()
})

it('leaves the keys of a field over it alone', async () => {
  const press = (target: Element) =>
    act(async () => target.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', code: 'Escape', bubbles: true, cancelable: true })))
  await press(host.querySelector('input')!)
  expect(onClose).not.toHaveBeenCalled()
  await press(document.body)
  expect(onClose).toHaveBeenCalledTimes(1)
})

it('closes on Back, without leaving the page', async () => {
  const before = window.location.href
  await act(async () => window.history.back())
  await settle()
  expect(onClose).toHaveBeenCalledTimes(1)
  expect(window.location.href).toBe(before)
})
