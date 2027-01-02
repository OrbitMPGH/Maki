import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { I18nProvider } from '@lingui/react'
import { MantineProvider } from '@mantine/core'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { beginSession } from '../../api/client'
import { i18n } from '../../i18n'
import { RatingPanel } from './RatingPanel'

const onChange = vi.fn()
let root: Root
let host: HTMLElement

beforeEach(async () => {
  vi.stubGlobal('fetch', () => new Promise(() => {}))
  i18n.loadAndActivate({ locale: 'en', messages: {} })
  host = document.body.appendChild(document.createElement('div'))
  root = createRoot(host)
  await act(async () =>
    root.render(
      <QueryClientProvider client={new QueryClient()}>
        <I18nProvider i18n={i18n}>
          <MantineProvider>
            <RatingPanel seriesId={1} value={6} finished={false} breakdown={undefined} onChange={onChange} />
          </MantineProvider>
        </I18nProvider>
      </QueryClientProvider>,
    ),
  )
})
afterEach(async () => {
  await act(async () => root.unmount())
  host.remove()
  onChange.mockClear()
  vi.unstubAllGlobals()
})

const press = (label: string) => act(async () => host.querySelector<HTMLElement>(`[aria-label="${label}"]`)!.click())
const type = (text: string) =>
  act(async () => {
    const field = host.querySelector('input')!
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(field, text)
    field.dispatchEvent(new Event('input', { bubbles: true }))
  })

it('saves a number still being typed when the page is reloaded', async () => {
  await press('Type a rating')
  await type('8')
  expect(onChange).not.toHaveBeenCalled()
  window.dispatchEvent(new Event('pagehide'))
  expect(onChange).toHaveBeenCalledExactlyOnceWith(8)
})

it('drops the rating when somebody else signed in while the panel was open', async () => {
  await press('Type a rating')
  await type('8')
  beginSession()
  await act(async () => root.render(null))
  expect(onChange).not.toHaveBeenCalled()
})
