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
let recordedInit: BootInitRecord | null = null
let recordedBoot: BootPayloadRecord | null = null
let bootRecordTimer: number | undefined
let bootInFlight: Promise<unknown> | null = null

function clearBootRecords() {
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

/** Tracks the preloaded cold-boot hydration promise so SW warm-up waits for it instead of re-fetching. */
export function trackBootInFlight(promise: Promise<unknown>): void {
  bootInFlight = promise
  void promise.finally(() => {
    if (bootInFlight === promise) bootInFlight = null
  })
}

/** Records the live `/initialize.json` response so a first-visit SW can seed its cache without a duplicate fetch. */
export function recordBootInit(apiRoot: string, payload: unknown): void {
  if (!pwaSupported()) return
  recordedInit = { apiRoot, payload }
  scheduleBootRecordExpiry()
}

/** Records the live `/api/v1/bootstrap` response so a first-visit SW can seed its cache without a duplicate fetch. */
export function recordBootPayload(userId: number, me: unknown, payload: unknown): void {
  if (!pwaSupported()) return
  recordedBoot = { userId, me, payload }
  scheduleBootRecordExpiry()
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
export async function warmBootstrap(currentUser: () => number | null | undefined): Promise<void> {
  try {
    if (bootInFlight) await bootInFlight.catch(() => {})
    const origin = window.location.origin
    const init = recordedInit
    const boot = recordedBoot
    const userId = currentUser() ?? boot?.userId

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

    if (!apiRoot || userId === null) return

    if (boot && (userId === undefined || boot.userId === userId)) {
      const targetCache = cacheNames.data(boot.userId)
      await Promise.all([
        cachePut(targetCache, `${origin}${apiRoot}/auth/me`, jsonCacheResponse(boot.me)),
        cachePut(targetCache, `${origin}${apiRoot}/bootstrap`, jsonCacheResponse(boot.payload)),
      ])
      clearBootRecords()
      return
    }

    const me = await fetch(`${apiRoot}/auth/me`, { credentials: 'same-origin' })
    await me.body?.cancel()
    if (!me.ok) return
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
