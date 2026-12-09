import { describe, it, expect, vi, afterEach } from 'vitest'
import { QueryClient } from '@tanstack/react-query'
import { optimistic } from '../api/optimistic'
import { dropAccountData, ME_QUERY_KEY } from '../api/auth'
import { runSeriesBulk } from '../api/seriesBulk'
import { ApiError } from '../api/client'
import * as client from '../api/client'
import * as signalr from '../api/signalr'
import * as db from '../pwa/db'
import * as swLib from '../lib/pwa/serviceWorker'
import { loadOfflineChapters } from '../pwa/offlineChapters'
import { noteSignedOut } from '../lib/pageState'

vi.mock('../api/signalr', { spy: true })
vi.mock('../api/client', { spy: true })
vi.mock('../pwa/db', { spy: true })
vi.mock('../lib/pwa/serviceWorker', { spy: true })

describe('optimistic (#25)', () => {
  it('skips rollback on error when a newer mutation for the same key is in flight', async () => {
    const qc = new QueryClient()
    const key = ['series', 1]
    qc.setQueryData(key, { title: 'initial' })

    const hooks = optimistic<{ title: string }>(qc, (vars) => [
      { key, update: (old: { title: string }) => ({ ...old, title: vars.title }), refetchOnSuccess: false },
    ])

    const snap1 = await hooks.onMutate({ title: 'first' })
    expect(qc.getQueryData(key)).toEqual({ title: 'first' })

    const snap2 = await hooks.onMutate({ title: 'second' })
    expect(qc.getQueryData(key)).toEqual({ title: 'second' })

    // First mutation fails while second is still in flight: must not clobber 'second'.
    hooks.onError(new Error('boom'), { title: 'first' }, snap1)
    expect(qc.getQueryData(key)).toEqual({ title: 'second' })

    hooks.onSettled(undefined, new Error('boom'), { title: 'first' })
    // Second mutation fails when it is the only one left: rolls back.
    hooks.onError(new Error('boom'), { title: 'second' }, snap2)
    expect(qc.getQueryData(key)).toEqual({ title: 'first' })
    hooks.onSettled(undefined, new Error('boom'), { title: 'second' })
  })

  it('refetches when a newer mutation failed while an older one was still in flight', async () => {
    const qc = new QueryClient()
    const key = ['series', 2]
    qc.setQueryData(key, { title: 'initial' })
    const invalidate = vi.spyOn(qc, 'invalidateQueries')

    const hooks = optimistic<{ title: string }>(qc, (vars) => [
      { key, update: (old: { title: string }) => ({ ...old, title: vars.title }), refetchOnSuccess: false },
    ])

    await hooks.onMutate({ title: 'older' })
    const newer = await hooks.onMutate({ title: 'newer' })

    // The newer one fails first: its rollback is skipped, so the cache still shows 'newer'.
    hooks.onError(new Error('boom'), { title: 'newer' }, newer)
    hooks.onSettled(undefined, new Error('boom'), { title: 'newer' })
    expect(invalidate).not.toHaveBeenCalled()

    // The older one succeeds: without a refetch the cache would keep the failed 'newer'.
    hooks.onSettled(undefined, null, { title: 'older' })
    expect(invalidate).toHaveBeenCalledWith({ queryKey: key, exact: true })
  })
})

describe('dropAccountData (#21)', () => {
  it('cancels in-flight ME_QUERY_KEY queries at the session boundary', () => {
    const qc = new QueryClient()
    const spy = vi.spyOn(qc, 'cancelQueries')
    dropAccountData(qc)
    expect(spy).toHaveBeenCalledWith({ queryKey: ME_QUERY_KEY })
  })
})

describe('seriesBulk.waitFor (#20)', () => {
  afterEach(() => {
    vi.restoreAllMocks()
    vi.useRealTimers()
  })

  it('settles immediately with stopped=true when aborted', async () => {
    vi.mocked(signalr.onHubEvent).mockReturnValue(() => {})
    const apiMock = vi.mocked(client.api).mockImplementation(async (path: string) => {
      if (path === '/series/refresh/bulk') {
        return { operationId: 'op-1', total: 2, skipped: [] }
      }
      if (path === '/series/bulk/op-1/cancel') return undefined
      return new Promise(() => {})
    })

    const ac = new AbortController()
    const promise = runSeriesBulk({ path: '/series/refresh/bulk' }, [1, 2], () => {}, ac.signal)
    await vi.waitFor(() => expect(apiMock).toHaveBeenCalledWith('/series/bulk/op-1'))
    ac.abort()
    const result = await promise
    expect(result.stopped).toBe(true)
  })

  it('settles after 3 consecutive poll failures instead of polling forever', async () => {
    vi.useFakeTimers()
    vi.mocked(signalr.onHubEvent).mockReturnValue(() => {})
    const apiMock = vi.mocked(client.api).mockImplementation(async (path: string) => {
      if (path === '/series/refresh/bulk') {
        return { operationId: 'op-2', total: 2, skipped: [] }
      }
      throw new ApiError(500, 'Server Error', null)
    })

    const ac = new AbortController()
    const promise = runSeriesBulk({ path: '/series/refresh/bulk' }, [1, 2], () => {}, ac.signal)
    // Initial poll + 2 interval ticks = 3 consecutive failures.
    await vi.advanceTimersByTimeAsync(5000)
    await vi.advanceTimersByTimeAsync(5000)
    const result = await promise
    expect(result.stopped).toBe(false)
    expect(apiMock).toHaveBeenCalledTimes(4)
  })
})

describe('offlineChapters session reset (#23)', () => {
  afterEach(() => {
    vi.restoreAllMocks()
  })

  it('resets loadingFor on noteSignedOut so the same user reloads on re-login', async () => {
    vi.mocked(swLib.pwaSupported).mockReturnValue(true)
    vi.mocked(swLib.postToWorker).mockResolvedValue()
    const listMock = vi.mocked(db.listOfflineChapters).mockResolvedValue([])

    await loadOfflineChapters(1)
    expect(listMock).toHaveBeenCalledTimes(1)

    noteSignedOut()
    await loadOfflineChapters(1)
    expect(listMock).toHaveBeenCalledTimes(2)
  })
})
