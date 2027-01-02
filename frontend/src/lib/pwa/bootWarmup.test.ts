import { QueryClient } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { hydratePreloadedBoot } from '../../api/bundles'
import { invalidateInitialize, type MakiPreloadBag } from '../../api/client'
import { cacheMatch, deleteCache } from './cache'
import { resetBootRecordsForTest, warmBootstrap } from './serviceWorker'
import { cacheNames } from '../../pwa/contract'
import { noteSignedOut } from '../pageState'
import { readRememberedStartPageTarget, rememberStartPageTarget } from '../startPage'

function jsonRes(body: unknown): Response {
  return new Response(JSON.stringify(body), {
    status: 200,
    headers: { 'Content-Type': 'application/json' },
  })
}

describe('cold boot preload and SW cache warm-up', () => {
  const win = window as Window & { __makiPreload?: MakiPreloadBag }

  beforeEach(async () => {
    invalidateInitialize()
    resetBootRecordsForTest()
    delete win.__makiPreload
    await deleteCache(cacheNames.meta)
    await deleteCache(cacheNames.data(7))
  })

  afterEach(async () => {
    invalidateInitialize()
    resetBootRecordsForTest()
    delete win.__makiPreload
    localStorage.removeItem('maki-signed-in')
    localStorage.removeItem('maki-start-route')
    sessionStorage.clear()
    await deleteCache(cacheNames.meta)
    await deleteCache(cacheNames.data(7))
    vi.restoreAllMocks()
  })

  it('seeds SW caches from preloaded cold-boot responses without duplicate fetch calls', async () => {
    const fetchSpy = vi.spyOn(globalThis, 'fetch').mockImplementation(() => {
      throw new Error('Unexpected duplicate fetch during cold boot warm-up')
    })

    const initPayload = {
      apiRoot: '/api/v1',
      setupNeeded: false,
      signInCovers: false,
      oidc: { enabled: false, displayName: '', localLoginRestricted: false },
    }
    const me = { id: 7, userName: 'alice', displayName: 'Alice', isAdmin: true, singleUser: true, permissionNames: ['Admin'] }
    const bootPayload = { me }

    win.__makiPreload = {
      init: Promise.resolve(jsonRes(initPayload)),
      bootstrap: Promise.resolve(jsonRes(bootPayload)),
    }

    const qc = new QueryClient()
    await hydratePreloadedBoot(qc)
    await warmBootstrap(() => 7)

    expect(fetchSpy).not.toHaveBeenCalled()

    const cachedInit = await cacheMatch(cacheNames.meta, `${window.location.origin}/initialize.json`)
    const cachedMe = await cacheMatch(cacheNames.data(7), `${window.location.origin}/api/v1/auth/me`)
    const cachedBoot = await cacheMatch(cacheNames.data(7), `${window.location.origin}/api/v1/bootstrap`)

    expect(await cachedInit?.json()).toEqual(initPayload)
    expect(await cachedMe?.json()).toEqual(me)
    expect(await cachedBoot?.json()).toEqual(bootPayload)
  })

  it('waits for an in-flight cold-boot hydration instead of racing with duplicate fetches', async () => {
    const fetchSpy = vi.spyOn(globalThis, 'fetch').mockImplementation(() => {
      throw new Error('Unexpected duplicate fetch while cold boot is in flight')
    })

    let resolveBoot!: (res: Response) => void
    const initPayload = {
      apiRoot: '/api/v1',
      setupNeeded: false,
      signInCovers: false,
      oidc: { enabled: false, displayName: '', localLoginRestricted: false },
    }
    const me = { id: 7, userName: 'alice', displayName: 'Alice', isAdmin: false, singleUser: true, permissionNames: [] }

    win.__makiPreload = {
      init: Promise.resolve(jsonRes(initPayload)),
      bootstrap: new Promise<Response>((resolve) => {
        resolveBoot = resolve
      }),
    }

    const qc = new QueryClient()
    const hydratePromise = hydratePreloadedBoot(qc)
    // Simulate controllerchange firing before /api/v1/bootstrap resolves.
    const warmPromise = warmBootstrap(() => undefined)

    resolveBoot(jsonRes({ me }))
    await Promise.all([hydratePromise, warmPromise])

    expect(fetchSpy).not.toHaveBeenCalled()
    const cachedBoot = await cacheMatch(cacheNames.data(7), `${window.location.origin}/api/v1/bootstrap`)
    expect(await cachedBoot?.json()).toEqual({ me })
  })

  it('never writes user caches when currentUser() is null even if a boot payload was recorded', async () => {
    const fetchSpy = vi.spyOn(globalThis, 'fetch').mockImplementation(() => {
      throw new Error('Unexpected fetch when signed out')
    })

    const initPayload = {
      apiRoot: '/api/v1',
      setupNeeded: false,
      signInCovers: false,
      oidc: { enabled: false, displayName: '', localLoginRestricted: false },
    }
    const me = { id: 7, userName: 'alice', displayName: 'Alice', isAdmin: false, singleUser: true, permissionNames: [] }

    win.__makiPreload = {
      init: Promise.resolve(jsonRes(initPayload)),
      bootstrap: Promise.resolve(jsonRes({ me })),
    }

    const qc = new QueryClient()
    await hydratePreloadedBoot(qc)
    await warmBootstrap(() => null)

    expect(fetchSpy).not.toHaveBeenCalled()
    expect(await cacheMatch(cacheNames.meta, `${window.location.origin}/initialize.json`)).toBeDefined()
    expect(await cacheMatch(cacheNames.data(7), `${window.location.origin}/api/v1/auth/me`)).toBeUndefined()
    expect(await cacheMatch(cacheNames.data(7), `${window.location.origin}/api/v1/bootstrap`)).toBeUndefined()
  })

  it('keeps the old user cache empty when noteSignedOut runs while warmBootstrap is paused mid-flight', async () => {
    const fetchSpy = vi.spyOn(globalThis, 'fetch').mockImplementation(() => {
      throw new Error('Unexpected fallback fetch after sign-out')
    })

    const initPayload = {
      apiRoot: '/api/v1',
      setupNeeded: false,
      signInCovers: false,
      oidc: { enabled: false, displayName: '', localLoginRestricted: false },
    }
    const me = { id: 7, userName: 'alice', displayName: 'Alice', isAdmin: false, singleUser: true, permissionNames: [] }

    win.__makiPreload = {
      init: Promise.resolve(jsonRes(initPayload)),
      bootstrap: Promise.resolve(jsonRes({ me })),
    }

    const qc = new QueryClient()
    await hydratePreloadedBoot(qc)

    let releaseFirstPut!: () => void
    let pausedFirstPut!: () => void
    const firstPutPaused = new Promise<void>((resolve) => {
      pausedFirstPut = resolve
    })
    const realPut = Cache.prototype.put
    let intercepted = false
    vi.spyOn(Cache.prototype, 'put').mockImplementation(async function (this: Cache, request, response) {
      if (!intercepted) {
        intercepted = true
        await realPut.call(this, request, response)
        pausedFirstPut()
        await new Promise<void>((resolve) => {
          releaseFirstPut = resolve
        })
        return
      }
      return realPut.call(this, request, response)
    })

    let activeUser: number | null = 7
    const warmPromise = warmBootstrap(() => activeUser)
    await firstPutPaused

    // Sign out while warmBootstrap is paused between /initialize.json and user cache writes.
    activeUser = null
    noteSignedOut()
    releaseFirstPut()
    await warmPromise

    expect(fetchSpy).not.toHaveBeenCalled()
    expect(await cacheMatch(cacheNames.data(7), `${window.location.origin}/api/v1/auth/me`)).toBeUndefined()
    expect(await cacheMatch(cacheNames.data(7), `${window.location.origin}/api/v1/bootstrap`)).toBeUndefined()
  })

  it('seeds /initialize.json immediately without waiting for a stalled /api/v1/bootstrap', async () => {
    const fetchSpy = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
      const url = typeof input === 'string' ? input : input instanceof URL ? input.href : input.url
      if (url.endsWith('/auth/me')) return new Response(null, { status: 401 })
      throw new Error(`Unexpected fetch: ${url}`)
    })

    const initPayload = {
      apiRoot: '/api/v1',
      setupNeeded: false,
      signInCovers: false,
      oidc: { enabled: false, displayName: '', localLoginRestricted: false },
    }

    win.__makiPreload = {
      init: Promise.resolve(jsonRes(initPayload)),
      bootstrap: new Promise<Response>(() => {}),
    }

    const qc = new QueryClient()
    const hydratePromise = hydratePreloadedBoot(qc)
    const warmPromise = warmBootstrap(() => undefined, 80)

    // /initialize.json lands before the bounded boot wait elapses.
    await vi.waitFor(async () => {
      const cachedInit = await cacheMatch(cacheNames.meta, `${window.location.origin}/initialize.json`)
      expect(await cachedInit?.json()).toEqual(initPayload)
    })

    await Promise.all([hydratePromise, warmPromise])
    expect(fetchSpy).toHaveBeenCalledWith('/api/v1/auth/me', { credentials: 'same-origin' })
  })

  it('round-trips remembered start page targets and ignores invalid values', () => {
    localStorage.removeItem('maki-start-route')
    expect(readRememberedStartPageTarget()).toBeNull()

    rememberStartPageTarget('/discover')
    expect(readRememberedStartPageTarget()).toBe('/discover')

    localStorage.setItem('maki-start-route', '/evil')
    expect(readRememberedStartPageTarget()).toBeNull()
    localStorage.removeItem('maki-start-route')
  })
})
