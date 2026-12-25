import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { QueryClient, QueryClientProvider, useQuery } from '@tanstack/react-query'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { useHoldSeriesPage } from './useHoldSeriesPage'

const GC = 90_000
const CHAPTER = 5 * 60_000

function Reader({ seriesId }: { seriesId: number | undefined }) {
  useHoldSeriesPage(seriesId)
  return null
}

let client: QueryClient
let root: ReturnType<typeof createRoot>
const show = (node: React.ReactNode) => act(async () => root.render(<QueryClientProvider client={client}>{node}</QueryClientProvider>))
const wait = (ms: number) => act(async () => vi.advanceTimersByTimeAsync(ms))

beforeEach(() => {
  vi.useFakeTimers()
  client = new QueryClient({ defaultOptions: { queries: { gcTime: GC } } })
  client.setQueryData(['series', 7], { id: 7, mangaBakaId: 70, coverUrl: null })
  client.setQueryData(['chapters', 7, 'summary'], { total: 62 })
  client.setQueryData(['recommendation-detail', '70'], { tags: [] })
  client.setQueryData(['reader-used'], { used: true })
  client.setQueryData(['series', 8], { id: 8, mangaBakaId: 80, coverUrl: null })
  root = createRoot(document.createElement('div'))
})
afterEach(async () => {
  await act(async () => root.unmount())
  client.clear()
  vi.useRealTimers()
})

it('keeps the open series through a chapter longer than the cache time, and nothing else', async () => {
  await show(<Reader seriesId={7} />)
  await wait(CHAPTER)
  expect(client.getQueryData(['series', 7])).toBeDefined()
  expect(client.getQueryData(['chapters', 7, 'summary'])).toBeDefined()
  expect(client.getQueryData(['recommendation-detail', '70'])).toBeDefined()
  expect(client.getQueryData(['reader-used'])).toBeDefined()
  expect(client.getQueryData(['series', 8])).toBeUndefined()
})

it('lets go once the reader closes to somewhere else', async () => {
  await show(<Reader seriesId={7} />)
  await wait(CHAPTER)
  await show(null)
  await wait(GC + 1)
  expect(client.getQueryCache().getAll()).toHaveLength(0)
})

it('lets go of the first series when the reader moves to another', async () => {
  await show(<Reader seriesId={7} />)
  await show(<Reader seriesId={8} />)
  await wait(CHAPTER)
  expect(client.getQueryData(['series', 7])).toBeUndefined()
  expect(client.getQueryData(['series', 8])).toBeDefined()
})

it('draws the held data at once and refreshes it behind, without fetching while the reader is open', async () => {
  const fetchSeries = vi.fn(async () => ({ id: 7, mangaBakaId: 70, coverUrl: null, read: 2 }))
  const seen: unknown[] = []
  function Page() {
    const { data } = useQuery({ queryKey: ['series', 7], queryFn: fetchSeries })
    seen.push((data as { read?: number } | undefined)?.read ?? (data ? 'held' : 'empty'))
    return null
  }
  await show(<Reader seriesId={7} />)
  // What the reader's closing write does, while it is still open for a hidden tab.
  await act(async () => client.invalidateQueries({ queryKey: ['series'] }))
  await wait(CHAPTER)
  expect(fetchSeries).not.toHaveBeenCalled()
  await show(<Page />)
  await wait(0)
  expect(seen[0]).toBe('held')
  expect(seen.at(-1)).toBe(2)
})
