import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'

vi.mock('../../api/apiHelpers', async (original) => ({ ...(await original<object>()), apiPut: vi.fn(async () => undefined) }))

import { apiPut } from '../../api/apiHelpers'
import type { ReaderManifest } from '../../api/reader'
import { DEFAULT_PREFS, useReaderPrefs } from './prefs'

const manifestOf = (seriesId: number, mode: string, prefsSource: string) =>
  ({ seriesId, prefs: { ...DEFAULT_PREFS, mode }, prefsSource, profileId: null, pinnedProfileId: null, autoProfileId: null }) as unknown as ReaderManifest

let api: ReturnType<typeof useReaderPrefs>
function Probe({ manifest }: { manifest: ReaderManifest }) {
  api = useReaderPrefs(manifest)
  return null
}

let root: Root
const show = (manifest: ReaderManifest) =>
  act(async () =>
    root.render(
      <QueryClientProvider client={client}>
        <Probe manifest={manifest} />
      </QueryClientProvider>,
    ),
  )
let client: QueryClient
beforeEach(() => {
  client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity } } })
  client.setQueryData(['reading-profiles'], [])
  root = createRoot(document.createElement('div'))
})
afterEach(async () => {
  await act(async () => root.unmount())
  vi.mocked(apiPut).mockClear()
})

it('writes an edit to the series it was made for when another one opens before it was saved', async () => {
  await show(manifestOf(1, 'paged', 'Series'))
  await act(async () => api.update({ mode: 'vertical' }))
  expect(apiPut).not.toHaveBeenCalled()
  await show(manifestOf(2, 'double', 'Global'))
  await act(() => new Promise((resolve) => setTimeout(resolve, 1000)))
  expect(vi.mocked(apiPut).mock.calls.map(([path, body]) => [path, (body as { prefs: { mode: string } }).prefs.mode])).toEqual([
    ['/reader/series/1/prefs', 'vertical'],
  ])
  expect(api.prefs.mode).toBe('double')
})

it('leaves the next series alone when a choice made for the last one is answered late', async () => {
  let answer!: (value: unknown) => void
  vi.mocked(apiPut).mockReturnValueOnce(new Promise((resolve) => (answer = resolve)) as never)
  await show(manifestOf(1, 'paged', 'Global'))
  await act(async () => api.setSelection('auto'))
  await show(manifestOf(2, 'double', 'Series'))
  await act(async () => answer({ prefs: { mode: 'vertical' }, source: 'Global', profileId: null, pinnedProfileId: null, autoProfileId: null }))
  expect([api.prefs.mode, api.source]).toEqual(['double', 'Series'])
})
