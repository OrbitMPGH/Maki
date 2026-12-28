import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

import { useApplyAnimeResume } from './animeResume'
import { READER_USED_KEY, useRestoreChaptersState, useSetChapterRead, useSetChaptersState, type ReadMark } from './reader'

/** Like the server: 400 past 2,000 chapters, and every change answered with what was there. */
const requests: { path: string; count: number }[] = []
/** Which request fails, counted from one. */
let failing = 0
let root: Root
let client: QueryClient

beforeEach(() => {
  requests.length = 0
  failing = 0
  client = new QueryClient({ defaultOptions: { queries: { staleTime: Infinity, retry: false } } })
  root = createRoot(document.createElement('div'))
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: string | URL | Request, init?: RequestInit) => {
      const path = String(input instanceof Request ? input.url : input).replace(/^.*\/reader/, '')
      const body = JSON.parse(String(init?.body ?? '{}')) as { chapterIds?: number[]; marks?: ReadMark[] }
      const items = body.chapterIds ?? body.marks ?? []
      // The first call of all asks where the API is.
      if (init?.method !== 'POST') return new Response('{"apiRoot":"/api/v1"}', { status: 200 })
      requests.push({ path, count: items.length })
      const ok = items.length <= 2000 && requests.length !== failing
      const answer = body.chapterIds
        ? { updated: items.length, before: body.chapterIds.map((chapterId) => ({ chapterId, markedAt: 'now', row: null })) }
        : { restored: items.length }
      return new Response(JSON.stringify(ok ? answer : { code: 'error.reader.tooManyChapters', error: 'Too many' }), {
        status: ok ? 200 : 400,
        headers: { 'Content-Type': 'application/json' },
      })
    }),
  )
})
afterEach(async () => {
  await act(async () => root.unmount())
  vi.unstubAllGlobals()
})

async function run<V, T>(useMutationHook: () => { mutateAsync: (vars: V) => Promise<T> }, vars: V): Promise<T> {
  let mutate: ((vars: V) => Promise<T>) | undefined
  function Probe() {
    mutate = useMutationHook().mutateAsync
    return null
  }
  await act(async () => root.render(<QueryClientProvider client={client}><Probe /></QueryClientProvider>))
  let answer: T
  await act(async () => {
    answer = await mutate!(vars)
  })
  return answer!
}

const chapterIds = Array.from({ length: 4500 }, (_, i) => i + 1)

describe('marking more chapters than one request takes', () => {
  it('marks them all, and undoes them all', async () => {
    const { updated, before } = await run(() => useSetChaptersState(7), { chapterIds, state: 'read' })
    expect(updated).toBe(4500)
    expect(before.map((mark) => mark.chapterId)).toEqual(chapterIds)
    expect(requests.map((r) => r.count)).toEqual([2000, 2000, 500])

    requests.length = 0
    await run(() => useRestoreChaptersState(7), before)
    expect(requests).toEqual([2000, 2000, 500].map((count) => ({ path: '/chapters/restore', count })))
  })

  it('puts back what was marked when a later request fails', async () => {
    failing = 2
    client.setQueryData(['reader-progress', 7], [])
    await expect(run(() => useSetChaptersState(7), { chapterIds, state: 'read' })).rejects.toThrow()
    expect(requests.map((r) => r.path)).toEqual(['/chapters/state', '/chapters/state', '/chapters/restore'])
    expect(requests[2].count).toBe(2000)
    expect(client.getQueryState(['reader-progress', 7])?.isInvalidated).toBe(true)
  })
})

// The first mark on an install is what makes the pages show read state at all.
it.each([
  ['one chapter', () => useSetChapterRead(7), { chapterId: 1, read: true }],
  ['several chapters', () => useSetChaptersState(7), { chapterIds: [1, 2], state: 'read' }],
  ['what the anime covered', () => useApplyAnimeResume(7), { markWatched: true }],
])('asks again whether anything was read after marking %s', async (_name, useMutationHook, vars) => {
  client.setQueryData(READER_USED_KEY, { used: false })
  await run(useMutationHook as unknown as () => { mutateAsync: (vars: unknown) => Promise<unknown> }, vars)
  expect(client.getQueryState(READER_USED_KEY)?.isInvalidated).toBe(true)
})
