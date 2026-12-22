import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import * as net from './net'
import { dataRoute } from './data'
import { currentUser, setUser } from './user'

vi.mock('./net', { spy: true })

describe('sw/data learnUser (#19)', () => {
  beforeEach(async () => {
    await setUser(1)
  })

  afterEach(() => {
    vi.restoreAllMocks()
  })

  it('ignores stale auth/me responses when the user changes mid-fetch', async () => {
    let resolveFetch!: (res: Response) => void
    vi.mocked(net.tryFetch).mockImplementation(
      () => new Promise<Response>((resolve) => {
        resolveFetch = resolve
      }),
    )
    const storeMock = vi.mocked(net.store).mockResolvedValue()

    const req = new Request('http://localhost/api/v1/auth/me')
    const event = { request: req, waitUntil: vi.fn() } as unknown as FetchEvent
    const routePromise = dataRoute(event, new URL(req.url))!

    await vi.waitFor(() => expect(net.tryFetch).toHaveBeenCalled())

    // User 2 signs in while user 1's auth/me is still in flight.
    await setUser(2)
    resolveFetch(
      new Response(JSON.stringify({ id: 1 }), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      }),
    )

    await routePromise
    expect(await currentUser()).toBe(2)
    expect(storeMock).not.toHaveBeenCalled()
  })
})
