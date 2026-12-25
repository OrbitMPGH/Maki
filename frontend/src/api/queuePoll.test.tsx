import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { expect, it, vi } from 'vitest'

vi.mock('../auth/AuthProvider', () => ({ AuthProvider: () => null, useAuth: () => ({ can: () => true }) }))

import { QUEUE_SUMMARY_KEY, seriesQueueKey, useSeriesQueue } from './hooks'
import type { QueueSummaryDto } from './types'

const summary = (active: number) => ({ active, awaitingImport: 0, failed: 0, waiting: 0 }) as QueueSummaryDto

// The series page asks for its own queue; downloads of other series change the summary every second.
it("renders a series' queue for a queue that turns busy, not for each count after that", async () => {
  const client = new QueryClient({ defaultOptions: { queries: { staleTime: Infinity, retry: false } } })
  client.setQueryData(QUEUE_SUMMARY_KEY, summary(0))
  client.setQueryData(seriesQueueKey(7), { items: [], total: 0 })
  let renders = 0
  function Probe() {
    useSeriesQueue(7)
    renders++
    return null
  }
  const root = createRoot(document.createElement('div'))
  await act(async () => root.render(<QueryClientProvider client={client}><Probe /></QueryClientProvider>))
  const setActive = (n: number) =>
    act(async () => {
      client.setQueryData(QUEUE_SUMMARY_KEY, summary(n))
      await new Promise((resolve) => setTimeout(resolve, 5))
    })

  const idle = renders
  await setActive(3)
  expect(renders).toBe(idle + 1)
  await setActive(4)
  await setActive(5)
  expect(renders).toBe(idle + 1)
  await act(async () => root.unmount())
})
