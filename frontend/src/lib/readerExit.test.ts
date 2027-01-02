import { QueryClient } from '@tanstack/react-query'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { api } from '../api/client'
import { continueAfterReader, readerContinueKey } from '../api/reader'
import { noteReaderExit } from './readerExit'

vi.mock('../api/client', async (original) => ({ ...(await original<typeof import('../api/client')>()), api: vi.fn() }))

const client = new QueryClient()
beforeEach(() => {
  vi.useFakeTimers()
  client.setQueryData(readerContinueKey(7), { chapterId: 44, page: 0 })
  vi.mocked(api).mockReset().mockResolvedValue({ chapterId: 45, page: 0 })
})
afterEach(() => {
  client.clear()
  vi.useRealTimers()
})

it('asks for the next chapter only once the reader has written its last page', async () => {
  let written = () => {}
  noteReaderExit(new Promise<void>((resolve) => (written = resolve)))
  const next = continueAfterReader(client, 7)
  await vi.advanceTimersByTimeAsync(500)
  expect(api).not.toHaveBeenCalled()
  written()
  await expect(next).resolves.toEqual({ chapterId: 45, page: 0 })
})

it('goes on when that write failed', async () => {
  noteReaderExit(Promise.reject(new Error('offline')))
  await expect(continueAfterReader(client, 7)).resolves.toEqual({ chapterId: 45, page: 0 })
})

it('answers with what the page had when the server takes too long', async () => {
  noteReaderExit(new Promise(() => {}))
  const next = continueAfterReader(client, 7)
  await vi.advanceTimersByTimeAsync(2000)
  await expect(next).resolves.toEqual({ chapterId: 44, page: 0 })
})
