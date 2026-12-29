import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, expect, it, vi } from 'vitest'

vi.mock('./apiHelpers', async (original) => ({ ...(await original<typeof import('./apiHelpers')>()), apiPost: vi.fn() }))

import { apiPost } from './apiHelpers'
import { useHoldHomeReading } from './home'

afterEach(() => vi.mocked(apiPost).mockReset())

it('puts the cards back when the hold could not be sent', async () => {
  const client = new QueryClient()
  const reading = { continueReading: [{ seriesId: 1 }, { seriesId: 2 }] }
  client.setQueryData(['home', 'reading'], reading)
  let fail: (error: unknown) => void = () => {}
  vi.mocked(apiPost).mockReturnValueOnce(new Promise((_, reject) => (fail = reject)))
  let hold: (ids: number[]) => void = () => {}
  function Probe() {
    hold = useHoldHomeReading().mutate
    return null
  }
  const root = createRoot(document.createElement('div'))
  await act(async () => root.render(<QueryClientProvider client={client}><Probe /></QueryClientProvider>))

  await act(async () => hold([2]))
  expect(client.getQueryData(['home', 'reading'])).toEqual({ continueReading: [{ seriesId: 1 }] })
  await act(async () => fail(new TypeError('Failed to fetch')))
  expect(client.getQueryData(['home', 'reading'])).toEqual(reading)
  await act(async () => root.unmount())
})
