import { cacheNames, SW_URL, type PageToWorker } from '../../pwa/contract'
import { cachePut } from './cache'

/**
 * Service workers, Cache Storage and Push exist only in a secure context. Most self-hosters reach
 * Maki over plain HTTP on the LAN, where all of this is absent and every caller has to cope.
 */
export function pwaSupported(): boolean {
  try {
    return window.isSecureContext && 'serviceWorker' in navigator && 'caches' in window
  } catch {
    return false
  }
}

/**
 * Whether a worker answers this tab's requests. False after a hard reload, which bypasses it, and
 * always on the dev server, which never registers one: saved chapters cannot be served then.
 */
export function workerControlsPage(): boolean {
  return pwaSupported() && navigator.serviceWorker.controller !== null
}

let registered = false

interface BootInitRecord {
  apiRoot: string
  payload: unknown
}

interface BootPayloadRecord {
  userId: number
  me: unknown
  payload: unknown
}

const BOOT_RECORD_TTL_MS = 10_000
const BOOT_WAIT_TIMEOUT_MS = 1_500
let recordedInit: BootInitRecord | null = null
let recordedBoot: BootPayloadRecord | null = null
let bootRecordTimer: number | undefined
let bootRecordGeneration = 0
let initInFlight: Promise<unknown> | null = null
let bootInFlight: Promise<unknown> | null = null

/** Drops recorded cold-boot payloads and invalidates any in-flight SW warm-up for the prior session. */
export function clearBootRecords(): void {
  bootRecordGeneration++
  if (bootRecordTimer !== undefined) {
    window.clearTimeout(bootRecordTimer)
    bootRecordTimer = undefined
  }
  recordedInit = null
  recordedBoot = null
}

function scheduleBootRecordExpiry() {
  if (typeof window === 'undefined') return
  if (bootRecordTimer !== undefined) window.clearTimeout(bootRecordTimer)
  bootRecordTimer = window.setTimeout(clearBootRecords, BOOT_RECORD_TTL_MS)
}

/** Tracks the preloaded `/initialize.json` promise so SW warm-up seeds it as soon as it resolves. */
export function trackInitInFlight(promise: Promise<unknown>): void {
  initInFlight = promise
  const clear = () => {
    if (initInFlight === promise) initInFlight = null
  }
  void promise.then(clear, clear)
}

/** Tracks the preloaded cold-boot hydration promise so SW warm-up waits for it instead of re-fetching. */
export function trackBootInFlight(promise: Promise<unknown>): void {
  bootInFlight = promise
  const clear = () => {
    if (bootInFlight === promise) bootInFlight = null
  }
  void promise.then(clear, clear)
}

/** Records the live `/initialize.json` response so a first-visit SW can seed its cache without a duplicate fetch. */
export function recordBootInit(apiRoot: string, payload: unknown): void {
  if (!pwaSupported() || workerControlsPage()) return
  recordedInit = { apiRoot, payload }
  scheduleBootRecordExpiry()
}

/** Records the live `/api/v1/bootstrap` response so a first-visit SW can seed its cache without a duplicate fetch. */
export function recordBootPayload(userId: number, me: unknown, payload: unknown): void {
  if (!pwaSupported() || workerControlsPage()) return
  recordedBoot = { userId, me, payload }
  scheduleBootRecordExpiry()
}

function waitBounded(promise: Promise<unknown> | null, timeoutMs: number): Promise<void> {
  if (!promise) return Promise.resolve()
  let timer: number | undefined
  return Promise.race([
    promise.then(
      () => {},
      () => {},
    ),
    new Promise<void>((resolve) => {
      timer = window.setTimeout(resolve, timeoutMs)
    }),
  ]).finally(() => {
    if (timer !== undefined) window.clearTimeout(timer)
  })
}

function jsonCacheResponse(payload: unknown): Response {
  return new Response(JSON.stringify(payload), {
    status: 200,
    headers: { 'Content-Type': 'application/json' },
  })
}

/**
 * Registers `/sw.js` once, from main.tsx, in production builds. `currentUser` reads the `me` query:
 * a number or null once known, undefined while it is still loading.
 */
export function registerServiceWorker(currentUser: () => number | null | undefined): void {
  if (registered || !pwaSupported()) return
  registered = true
  const container = navigator.serviceWorker
  // A worker that installs after sign-in, or replaces one that never heard of this user, still has
  // to be told who is signed in.
  const repost = () => {
    const userId = currentUser()
    if (userId !== undefined) void postToWorker({ type: 'user', userId })
  }
  container.register(SW_URL, { scope: '/', updateViaCache: 'none' }).catch((err: unknown) => {
    console.error('Service worker registration failed', err)
  })
  void container.ready.then(repost)
  container.addEventListener('controllerchange', () => {
    repost()
    void warmBootstrap(currentUser)
  })
}

/**
 * On the first visit the page's bootstrap requests go out before the worker controls it, so neither
 * is cached and the next offline launch shows the login form. Once the worker takes control, seed
 * Cache Storage from the already-fetched boot payloads when available (avoiding duplicate cold-boot
 * requests), falling back to a network fetch only for anything not already received.
 */
export async function warmBootstrap(
  currentUser: () => number | null | undefined,
  waitTimeoutMs = BOOT_WAIT_TIMEOUT_MS,
): Promise<void> {
  try {
    const generation = bootRecordGeneration
    await waitBounded(initInFlight, waitTimeoutMs)
    const origin = window.location.origin
    const init = recordedInit

    let apiRoot: string | null = null
    if (init) {
      apiRoot = init.apiRoot
      await cachePut(cacheNames.meta, `${origin}/initialize.json`, jsonCacheResponse(init.payload))
    } else {
      const res = await fetch('/initialize.json', { cache: 'no-cache' })
      if (!res.ok) return
      const parsed = (await res.json()) as { apiRoot?: unknown }
      if (typeof parsed.apiRoot !== 'string') return
      apiRoot = parsed.apiRoot
    }

    if (!apiRoot || bootRecordGeneration !== generation || currentUser() === null) return

    await waitBounded(bootInFlight, waitTimeoutMs)
    if (bootRecordGeneration !== generation) return

    const boot = recordedBoot
    const current = currentUser()
    const userId = current === undefined ? boot?.userId : current
    if (userId === null) return

    const canWriteUserCache = (expectedUserId: number): boolean => {
      if (bootRecordGeneration !== generation) return false
      const latest = currentUser()
      if (latest === null) return false
      return latest === undefined || latest === expectedUserId
    }

    if (boot && (userId === undefined || boot.userId === userId)) {
      const targetCache = cacheNames.data(boot.userId)
      if (!canWriteUserCache(boot.userId)) return
      await cachePut(targetCache, `${origin}${apiRoot}/auth/me`, jsonCacheResponse(boot.me))
      if (!canWriteUserCache(boot.userId)) return
      await cachePut(targetCache, `${origin}${apiRoot}/bootstrap`, jsonCacheResponse(boot.payload))
      if (bootRecordGeneration === generation) clearBootRecords()
      return
    }

    if (bootRecordGeneration !== generation || currentUser() === null) return
    const me = await fetch(`${apiRoot}/auth/me`, { credentials: 'same-origin' })
    await me.body?.cancel()
    if (!me.ok || bootRecordGeneration !== generation || currentUser() === null) return
    const headers: Record<string, string> = { 'X-Maki-Language': document.documentElement.lang || 'en' }
    const timeZone = Intl.DateTimeFormat().resolvedOptions().timeZone
    if (timeZone) headers['X-Maki-TimeZone'] = timeZone
    const res = await fetch(`${apiRoot}/bootstrap`, { credentials: 'same-origin', headers })
    await res.body?.cancel()
  } catch {
    // Unreachable right now; the next controlled load caches both.
  }
}

/** Test-only reset for unit tests covering cold-boot SW cache seeding. */
export function resetBootRecordsForTest(): void {
  clearBootRecords()
  initInFlight = null
  bootInFlight = null
}

/**
 * Waits for an active worker rather than posting to `controller`, which stays null on the first
 * visit until a reload, so a message sent while the worker installs is not lost.
 */
export async function postToWorker(message: PageToWorker): Promise<void> {
  if (!registered) return
  try {
    const registration = await navigator.serviceWorker.ready
    registration.active?.postMessage(message)
  } catch {
    // No worker after all; it reads the session from IDB when it does start.
  }
}
