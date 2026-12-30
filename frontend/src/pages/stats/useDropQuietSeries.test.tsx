import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { i18n } from '@lingui/core'
import { I18nProvider } from '@lingui/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, expect, it, vi } from 'vitest'
import type { BehaviourSeries } from '../../api/hooks'

vi.mock('../../auth/AuthProvider', () => ({ AuthProvider: () => null, useAuth: () => ({ can: () => true }) }))

import { useDropQuietSeries } from './useDropQuietSeries'

afterEach(() => vi.unstubAllGlobals())

const quiet = (seriesId: number) => ({ seriesId, title: `Series ${seriesId}`, coverUrl: null, lastReadAt: null }) as BehaviourSeries

it('shows a dropped series again once the figures left it out and name it later', async () => {
  vi.stubGlobal('fetch', async () => new Response(JSON.stringify({ id: 1, readingStatus: 'Reading' }), { status: 200 }))
  i18n.loadAndActivate({ locale: 'en', messages: {} })
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  let hook!: ReturnType<typeof useDropQuietSeries>
  function Probe({ listed }: { listed: BehaviourSeries[] }) {
    hook = useDropQuietSeries(listed)
    return null
  }
  const root = createRoot(document.createElement('div'))
  const show = (...ids: number[]) =>
    act(async () =>
      root.render(
        <I18nProvider i18n={i18n}>
          <QueryClientProvider client={client}><Probe listed={ids.map(quiet)} /></QueryClientProvider>
        </I18nProvider>,
      ),
    )

  await show(1, 2)
  await act(async () => hook.drop(quiet(1)))
  await show(1, 2)
  expect([...hook.dropped]).toEqual([1])

  await show(2)
  expect([...hook.dropped]).toEqual([])
  await show(1, 2)
  expect([...hook.dropped]).toEqual([])
  await act(async () => root.unmount())
})
