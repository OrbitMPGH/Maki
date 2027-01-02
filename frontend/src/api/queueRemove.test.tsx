import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, expect, it, vi } from 'vitest'

vi.mock('../auth/AuthProvider', () => ({ AuthProvider: () => null, useAuth: () => ({ can: () => true }) }))

import { useRemoveQueueItem } from './hooks'
import { QUEUE_BY_SERIES_KEY, QUEUE_WAITING_KEY } from './queuePatch'
import type { QueueSeriesPageDto } from './queueSeries'
import type { QueueItemDto } from './types'

afterEach(() => vi.unstubAllGlobals())

const item = (id: number) => ({ id, seriesId: 1, status: 'Queued' }) as unknown as QueueItemDto
const ids = (rows: QueueItemDto[] | undefined) => rows?.map((row) => row.id)

it('puts a download back where it was when it could not be removed', async () => {
  let refuse!: () => void
  vi.stubGlobal('fetch', () => new Promise<Response>((resolve) => {
    refuse = () => resolve(new Response(JSON.stringify({ error: 'The database is locked' }), { status: 500 }))
  }))
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity } } })
  const waiting = [...QUEUE_WAITING_KEY, 1]
  client.setQueryData(waiting, [item(1), item(2), item(3)])
  client.setQueryData(QUEUE_BY_SERIES_KEY, { running: [item(2), item(4)] } as unknown as QueueSeriesPageDto)
  const lists = () => [
    ids(client.getQueryData<QueueItemDto[]>(waiting)),
    ids(client.getQueryData<QueueSeriesPageDto>(QUEUE_BY_SERIES_KEY)?.running),
  ]

  let remove!: ReturnType<typeof useRemoveQueueItem>
  function Probe() {
    remove = useRemoveQueueItem()
    return null
  }
  const root = createRoot(document.createElement('div'))
  await act(async () => root.render(<QueryClientProvider client={client}><Probe /></QueryClientProvider>))
  const settle = () => act(() => new Promise((resolve) => setTimeout(resolve, 5)))

  await act(async () => remove.mutate({ id: 2 } as Parameters<typeof remove.mutate>[0]))
  await settle()
  expect(lists()).toEqual([[1, 3], [4]])
  refuse()
  await settle()
  expect(lists()).toEqual([[1, 2, 3], [2, 4]])
  await act(async () => root.unmount())
})
