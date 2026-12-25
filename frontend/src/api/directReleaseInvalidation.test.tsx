import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, expect, it, vi } from 'vitest'

vi.mock('../auth/AuthProvider', () => ({ AuthProvider: () => null, useAuth: () => ({ can: () => true }) }))

import { useCreateMapping, useDeleteMapping, useRefreshSeries, useRemoveMapping, useUpdateMapping } from './hooks'
import type { SourceMappingDto } from './types'

afterEach(() => vi.unstubAllGlobals())

// The Sources panel lists a source's whole volumes from this query, next to the mappings.
it.each([
  ['linking a source', () => useCreateMapping(), { seriesId: 7, sourceName: 's', sourceSeriesId: 'x', url: 'u' }],
  ['editing a source', () => useUpdateMapping(), { id: 3, seriesId: 7 } as SourceMappingDto],
  ['deleting a source', () => useDeleteMapping(), { id: 3, seriesId: 7 }],
  ['removing a source', () => useRemoveMapping(), { id: 3, seriesId: 7, deleteFiles: false }],
  ['refreshing the series', () => useRefreshSeries(), 7],
])('asks for the volumes of the sources again after %s', async (_name, useMutationHook, variables) => {
  vi.stubGlobal('fetch', vi.fn(async () => new Response('{}', { status: 200, headers: { 'Content-Type': 'application/json' } })))
  const client = new QueryClient({ defaultOptions: { queries: { staleTime: Infinity, retry: false } } })
  client.setQueryData(['direct-releases', 7], [])
  client.setQueryData(['direct-releases', 8], [])
  let mutate: ((v: never) => Promise<unknown>) | undefined
  function Probe() {
    mutate = (useMutationHook() as { mutateAsync: (v: never) => Promise<unknown> }).mutateAsync
    return null
  }
  const root = createRoot(document.createElement('div'))
  await act(async () => root.render(<QueryClientProvider client={client}><Probe /></QueryClientProvider>))
  await act(async () => {
    await mutate!(variables as never)
  })
  expect(client.getQueryState(['direct-releases', 7])?.isInvalidated).toBe(true)
  expect(client.getQueryState(['direct-releases', 8])?.isInvalidated).toBe(false)
  await act(async () => root.unmount())
})
